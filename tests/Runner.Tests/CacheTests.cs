using System.Collections.Concurrent;
using Runner.Core;
using Runner.Minecraft;
using Runner.Worker;

namespace Runner.Tests;

public sealed class CacheTests : IDisposable
{
    private static readonly byte[] Data = "pinned Forge runtime file"u8.ToArray();
    private static readonly RuntimeFile Item = new("runtime/game.jar", Protocol.Hash(Data), Data.Length);
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("RunnerCache-");
    private VerifiedCache Cache => new(Path.Combine(folder.FullName, "cache"));
    private string Destination => Cache.Location(Item.Path);

    private sealed class Source(Func<long, Stream>? open = null) : IWorkSource
    {
        public readonly ConcurrentQueue<long> Offsets = new();
        public Task<Reply> ExchangeAsync(Request request, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> OpenAsync(string sha256, long offset, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal(Item.Sha256, sha256);
            Offsets.Enqueue(offset);
            return Task.FromResult(open?.Invoke(offset) ?? new MemoryStream(Data[checked((int)offset)..], false));
        }
    }

    // Return the prefix in one read, then fail the actual I/O operation.
    private sealed class BrokenStream(Func<Exception> failure) : MemoryStream(Data[..7], false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            Position == Length ? ValueTask.FromException<int>(failure()) : base.ReadAsync(buffer, ct);
    }

    private sealed class OversizedStream(bool split) : MemoryStream([.. Data, 0xff], false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            base.ReadAsync(split && Position == 0 ? buffer[..Math.Min(buffer.Length, Data.Length)] : buffer, ct);
    }

    // Each call creates a new cache instance so no in-memory state survives a restart.
    private Task Populate(Source source, RuntimeFile[]? files = null, CancellationToken ct = default) =>
        Cache.PopulateAsync(files ?? [Item], source, _ => { }, ct);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DroppedStreamRetriesAtTheNumberOfBytesAlreadyWritten(bool earlyEof)
    {
        var source = new Source(offset =>
        {
            if (offset != 0) return new MemoryStream(Data[(int)offset..]);
            return earlyEof ? new MemoryStream(Data[..7]) : new BrokenStream(() => new IOException("connection reset"));
        });
        await Populate(source);
        Assert.Equal(new long[] { 0, 7 }, source.Offsets);
        Assert.Equal(Data, File.ReadAllBytes(Destination));
        Assert.False(File.Exists(Destination + ".part"));
    }

    [Fact]
    public async Task CancellationKeepsOnlyThePrefixAndRestartRequestsTheRemainder()
    {
        using var cts = new CancellationTokenSource();
        var interrupted = new Source(_ => new BrokenStream(() =>
        {
            cts.Cancel();
            return new OperationCanceledException(cts.Token);
        }));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Populate(interrupted, ct: cts.Token));
        Assert.False(File.Exists(Destination));
        Assert.Equal(Data[..7], File.ReadAllBytes(Destination + ".part"));
        var restarted = new Source();
        await Populate(restarted);
        Assert.Equal(7, Assert.Single(restarted.Offsets));
        Assert.Equal(Data, File.ReadAllBytes(Destination));
        Assert.False(File.Exists(Destination + ".part"));
    }

    [Fact]
    public async Task EqualDigestsTransferOnceAndVerifiedFilesSurviveRestart()
    {
        var second = Item with { Path = "other/alias.jar" };
        var source = new Source();
        await Populate(source, [Item, second]);
        Assert.Equal(0, Assert.Single(source.Offsets));
        Assert.Equal(Data, File.ReadAllBytes(Destination));
        Assert.Equal(Data, File.ReadAllBytes(Cache.Location(second.Path)));
        Assert.Equal(2 * Item.Size, Cache.Bytes);
        var offline = new Source();
        await Populate(offline, [second, Item]);
        Assert.Empty(offline.Offsets);
        File.WriteAllBytes(Destination, new byte[Data.Length]);
        await Populate(offline, [Item, second]);
        Assert.Empty(offline.Offsets);
        Assert.Equal(Data, File.ReadAllBytes(Destination));
        Cache.Clear();
        Assert.Equal(0, Cache.Bytes);
    }

    [Fact]
    public async Task MissingCountIncludesAliasesButNotExistingCorruptFiles()
    {
        var cache = Cache;
        var second = Item with { Path = "other/alias.jar" };
        var source = new Source();
        Task<int> Prepare() => cache.PopulateAndCountMissingAsync([Item, second], source, _ => { }, default);
        Assert.Equal(2, await Prepare());
        Assert.Equal(0, await Prepare());
        File.WriteAllBytes(Destination, new byte[Data.Length]);
        Assert.Equal(0, await Prepare());
        Assert.Equal(Data, File.ReadAllBytes(Destination));
        File.Delete(Destination);
        Assert.Equal(1, await Prepare());
        Assert.Equal(Data, File.ReadAllBytes(Destination));
        Assert.Single(source.Offsets);
    }

    [Fact]
    public async Task CorruptCacheEntryOfTheCorrectLengthIsFetchedAgain()
    {
        await Populate(new Source());
        File.WriteAllBytes(Destination, new byte[Data.Length]);
        var repair = new Source();
        await Populate(repair);
        Assert.Equal(0, Assert.Single(repair.Offsets));
        Assert.Equal(Data, File.ReadAllBytes(Destination));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(100)]
    public async Task InvalidPartialNeverBecomesTheFinalFile(int badLength)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Destination)!);
        File.WriteAllBytes(Destination + ".part", new byte[badLength]);
        var repair = new Source();
        await Populate(repair);
        Assert.Equal(0, repair.Offsets.Last());
        Assert.Equal(Data, File.ReadAllBytes(Destination));
        Assert.False(File.Exists(Destination + ".part"));
    }

    [Fact]
    public async Task WrongDigestCannotPublishAnyCopy()
    {
        var source = new Source(_ => new MemoryStream(new byte[Data.Length]));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Populate(source, [Item, Item with { Path = "second.jar" }]));
        Assert.NotEmpty(source.Offsets);
        Assert.All(source.Offsets, offset => Assert.Equal(0, offset));
        Assert.Equal(0, Cache.Bytes);
        Assert.False(File.Exists(Destination));
        Assert.False(File.Exists(Cache.Location("second.jar")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SurplusBytesInvalidateTheTransferEvenAtAnExactReadBoundary(bool split)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => Populate(new Source(_ => new OversizedStream(split))));
        Assert.False(File.Exists(Destination));
        Assert.False(File.Exists(Destination + ".part"));
        var retry = new Source();
        await Populate(retry);
        Assert.Equal(0, Assert.Single(retry.Offsets));
    }

    private async Task RejectBeforeDownload(params RuntimeFile[] files)
    {
        var source = new Source();
        await Assert.ThrowsAsync<InvalidDataException>(() => Populate(source, files));
        Assert.Empty(source.Offsets);
        Assert.Equal(0, Cache.Bytes);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(128L * 1024 * 1024 + 1)]
    public Task InvalidSizeFailsBeforeOpeningAStream(long size) =>
        RejectBeforeDownload(Item with { Size = size, Sha256 = size == 0 ? Protocol.Hash([]) : Item.Sha256 });

    [Fact]
    public Task MalformedHashIsRejected() => RejectBeforeDownload(Item with { Sha256 = "bad" });

    [Fact]
    public Task SameHashCannotDeclareTwoSizes() =>
        RejectBeforeDownload(Item, Item with { Path = "second.jar", Size = Item.Size + 1 });

    [Theory]
    [InlineData("runtime/game.jar")]
    [InlineData("Runtime/GAME.jar")]
    [InlineData("runtime/game.jar.part")]
    public Task ConflictingFinalOrPartialPathsAreRejected(string path) =>
        RejectBeforeDownload(Item, Item with { Path = path, Sha256 = Protocol.Hash("other"u8) });

    [Theory]
    [InlineData("../outside")]
    [InlineData("runtime/../../outside")]
    [InlineData("runtime//game.jar")]
    [InlineData("./game.jar")]
    [InlineData("runtime\\..\\outside")]
    [InlineData("C:/outside")]
    [InlineData("/outside")]
    [InlineData("file:stream")]
    [InlineData("folder./game.jar")]
    [InlineData("folder /game.jar")]
    public void RejectsUnsafePaths(string path) =>
        Assert.Throws<InvalidDataException>(() => Cache.Location(path));

    [Fact]
    public async Task LinksInDirectoryFileOrPartialCannotWriteOutsideCache()
    {
        var external = folder.CreateSubdirectory("external");
        string target = Path.Combine(external.FullName, "game.jar");
        File.WriteAllText(target, "untouched");
        string root = folder.CreateSubdirectory("cache").FullName;
        string runtime = Path.Combine(root, "runtime");
        var source = new Source();
        Directory.CreateSymbolicLink(runtime, external.FullName);
        await Assert.ThrowsAsync<InvalidDataException>(() => Populate(source));
        Directory.Delete(runtime);
        Directory.CreateDirectory(runtime);
        foreach (string suffix in new[] { "", ".part" })
        {
            string link = Path.Combine(runtime, "game.jar" + suffix);
            File.CreateSymbolicLink(link, target);
            await Assert.ThrowsAsync<InvalidDataException>(() => Populate(source));
            File.Delete(link);
        }
        Assert.Empty(source.Offsets);
        Assert.Equal("untouched", File.ReadAllText(target));
    }

    public void Dispose() => folder.Delete(recursive: true);
}
