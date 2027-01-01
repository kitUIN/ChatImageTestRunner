using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Runner.Core;
using Runner.Minecraft;
using Runner.Worker;

namespace Runner.Tests;

public sealed class RuntimeFileStoreTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("Runner-Shared-");
    private static readonly byte[] Data = new byte[128 * 1024];
    private static readonly string Sha = Protocol.Hash(Data);
    private static readonly RuntimeFile ObjectFile = new(Sha, Sha, Data.Length);
    private string At(string relative) => Path.Combine(root.FullName, ".local", relative);
    private VerifiedCache Cache(string batch) => new(At(batch + "/state/objects"), shareRuntime: true);
    private string Pool => At("shared-runtime-v1");

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileId { public ulong Volume, Low, High; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileId id, int size);

    internal static FileId Identity(string path)
    {
        using var file = File.OpenRead(path);
        Assert.True(GetFileInformationByHandleEx(file.SafeFileHandle, 18, out var id, Marshal.SizeOf<FileId>()));
        return id;
    }

    private sealed class Source(byte[] data) : IWorkSource
    {
        public long? Offset { get; private set; }
        public Task<Reply> ExchangeAsync(Request request, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> OpenAsync(string sha256, long offset, CancellationToken ct)
        {
            Offset = offset;
            return Task.FromResult<Stream>(new MemoryStream(data[(int)offset..]));
        }
    }

    private static Task Populate(VerifiedCache cache, Source source) =>
        cache.PopulateAsync([ObjectFile], source, _ => { }, default, environmentObject: true);

    [Fact]
    public async Task ConcurrentBatchesShareOneProtectedFileAndCanBeRemovedIndependently()
    {
        if (!OperatingSystem.IsWindows()) return;
        var caches = Enumerable.Range(0, 8).Select(i => Cache($"plan/batch-{i}")).ToArray();
        await Task.WhenAll(caches.Select(c => Populate(c, new Source(Data))));
        var entry = Assert.Single(Directory.GetFiles(Pool, "*", SearchOption.AllDirectories));
        Assert.Equal(Sha, Path.GetFileName(entry));
        Assert.All(caches, c => Assert.Equal(Identity(entry), Identity(c.Location(Sha))));
        Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(caches[0].Location(Sha), "x"));
        Assert.Throws<UnauthorizedAccessException>(() => File.AppendAllText(caches[1].Location(Sha), "x"));
        var offline = new Source([]);
        await Populate(caches[0], offline);
        Assert.Null(offline.Offset);
        caches[0].Clear();
        File.Delete(entry);
        Assert.Equal(Data, File.ReadAllBytes(caches[1].Location(Sha)));
    }

    [Fact]
    public async Task PoolCannotReplaceRemoteAuthorizationOrBypassValidationAndResume()
    {
        if (!OperatingSystem.IsWindows()) return;
        await Populate(Cache("first"), new Source(Data));
        var other = Cache("other");
        byte[] bad = Data.ToArray();
        bad[7] = 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => Populate(other, new Source(bad)));
        Assert.False(File.Exists(other.Location(Sha)));
        File.WriteAllBytes(other.Location(Sha) + ".part", Data[..123]);
        var valid = new Source(Data);
        await Populate(other, valid);
        Assert.Equal(123L, valid.Offset);
        Assert.False(File.Exists(other.Location(Sha) + ".part"));
        Assert.Equal(Identity(Cache("first").Location(Sha)), Identity(other.Location(Sha)));
    }

    [Fact]
    public async Task InvalidOrWritablePoolEntryIsLeftAloneAndCacheUsesPrivateCopy()
    {
        if (!OperatingSystem.IsWindows()) return;
        await Populate(Cache("first"), new Source(Data));
        var entry = Assert.Single(Directory.GetFiles(Pool, "*", SearchOption.AllDirectories));
        File.Delete(entry);
        File.WriteAllBytes(entry, Data);
        var next = Cache("second");
        await Populate(next, new Source(Data));
        Assert.NotEqual(Identity(entry), Identity(next.Location(Sha)));
        File.WriteAllText(entry, "corrupt");
        var third = Cache("third");
        await Populate(third, new Source(Data));
        Assert.Equal("corrupt", File.ReadAllText(entry));
        Assert.Equal(Data, File.ReadAllBytes(next.Location(Sha)));
        Assert.Equal(Data, File.ReadAllBytes(third.Location(Sha)));
    }

    [Fact]
    public async Task WrongProtectedContentCannotPoisonAnotherBatchOrPreventRepair()
    {
        if (!OperatingSystem.IsWindows()) return;
        var first = Cache("first");
        await Populate(first, new Source(Data));
        byte[] different = Data.ToArray();
        different[0] = 17;
        var other = Protocol.Hash(different);
        await first.PopulateAsync([new(other, other, different.Length)], new Source(different), _ => { },
            default, environmentObject: true);
        var directory = Assert.Single(Directory.GetDirectories(Pool));
        File.Move(Path.Combine(directory, other), Path.Combine(directory, Sha), true);
        var second = Cache("second");
        await Populate(second, new Source(Data));
        Assert.Equal(Data, File.ReadAllBytes(second.Location(Sha)));
        Assert.Equal(different, File.ReadAllBytes(Path.Combine(directory, Sha)));
        File.Move(first.Location(other), first.Location(Sha), true);
        await Populate(first, new Source(Data));
        Assert.Equal(Data, File.ReadAllBytes(first.Location(Sha)));
        Assert.Equal(different, File.ReadAllBytes(Path.Combine(directory, Sha)));
    }

    [Fact]
    public async Task ServerLibrariesAndBaselineRuntimeShareBytesButModsAndSourcesStayPrivate()
    {
        if (!OperatingSystem.IsWindows()) return;
        var cache = new VerifiedCache(At("boot/cache"), shareRuntime: true);
        var library = ObjectFile with { Path = "runtime/client/libraries/game.jar" };
        var mod = ObjectFile with { Path = "jars/test/release.jar" };
        await cache.PopulateAsync([library, mod], new Source(Data), _ => { }, default);
        var input = At("install.jar");
        File.WriteAllBytes(input, Data);
        var dest = At("server.jar");
        new ServerJarStore(At("server/node")).Stage(input, dest, "libraries/game.jar");
        Assert.Equal(Identity(dest), Identity(cache.Location(library.Path)));
        File.WriteAllText(input, "updated");
        File.WriteAllText(cache.Location(mod.Path), "changed");
        Assert.Equal(Data, File.ReadAllBytes(dest));
    }

    [Fact]
    public async Task OffOrUnsafeLocationCannotPublishSharedContent()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Null(RuntimeFileStore.Resolve(root.FullName, null));
        Assert.Null(RuntimeFileStore.Resolve(At("worker"), "off"));
        Assert.Null(RuntimeFileStore.Resolve(At("worker"), "relative"));
        Assert.NotNull(RuntimeFileStore.Resolve(root.FullName, root.FullName));
        var external = root.CreateSubdirectory("other");
        Directory.CreateDirectory(At("worker"));
        Directory.CreateSymbolicLink(Pool, external.FullName);
        try
        {
            var cache = Cache("worker");
            await Populate(cache, new Source(Data));
            Assert.Empty(external.GetFileSystemInfos());
            Assert.Equal(Data, File.ReadAllBytes(cache.Location(Sha)));
        }
        finally { Directory.Delete(Pool); }
    }

    public void Dispose() => root.Delete(true);
}
