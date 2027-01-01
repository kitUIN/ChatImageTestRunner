using Runner.Minecraft;

namespace Runner.Tests;

public sealed class ServerJarStoreTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("RunnerJarStore-");
    private string PathFor(string name) => Path.Combine(root.FullName, name);
    private ServerJarStore Store => new(root.FullName);
    private string Pool => PathFor("cache/server-jars-v1");

    [Theory]
    [InlineData(@"libraries\net\example\lib.jar", true)]
    [InlineData("versions/1.20.1/paper.jar", true)]
    [InlineData("server.jar", true)]
    [InlineData("cache/mojang_1.20.1.jar", true)]
    [InlineData("cache/patched.jar", false)]
    [InlineData("libraries/win_args.txt", false)]
    [InlineData("libraries/../mods/mod.jar", false)]
    [InlineData("plugins/ChatImage.jar", false)]
    [InlineData("mods/server.jar", false)]
    [InlineData("world/level.dat", false)]
    public void SharesOnlyRuntimeInputs(string path, bool allowed) =>
        Assert.Equal(allowed, ServerJarStore.Shareable(path));

    [Fact]
    public void TwoRunsShareProtectedBytesButNotTheInstallationOrMutableFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        var src = PathFor("src.jar");
        File.WriteAllText(src, "original");
        var a = PathFor("a.jar");
        var b = PathFor("b.jar");
        Store.Stage(src, a, "libraries/lib.jar");
        Store.Stage(src, b, "server.jar");
        Assert.Single(Directory.GetFiles(Pool));
        Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(a, "corruption"));
        Assert.Throws<UnauthorizedAccessException>(() => File.AppendAllText(b, "corruption"));
        File.WriteAllText(src, "updated");
        Store.Stage(src, PathFor("c.jar"), "server.jar");
        Assert.Equal("updated", File.ReadAllText(PathFor("c.jar")));
        Assert.Equal(2, Directory.GetFiles(Pool).Length);
        Store.Stage(src, PathFor("mod.jar"), "mods/ChatImage.jar");
        File.WriteAllText(PathFor("mod.jar"), "separate");
        Assert.Equal("updated", File.ReadAllText(src));
        File.Delete(a);
        Directory.Delete(Pool, true);
        Assert.Equal("original", File.ReadAllText(b));
    }

    [Fact]
    public void NeverUsesOrChangesAnUntrustedCacheEntry()
    {
        var src = PathFor("src.jar");
        File.WriteAllText(src, "original");
        var entry = Path.Combine(Directory.CreateDirectory(Pool).FullName, ServerRuntime.Hash(src));
        File.WriteAllText(entry, "corrupt!");
        Store.Stage(src, PathFor("a.jar"), "server.jar");
        Assert.Equal("original", File.ReadAllText(PathFor("a.jar")));
        Assert.Equal("corrupt!", File.ReadAllText(entry));
        File.WriteAllText(entry, "original");
        Store.Stage(src, PathFor("b.jar"), "server.jar");
        File.WriteAllText(entry, "changed");
        Assert.Equal("original", File.ReadAllText(PathFor("b.jar")));
    }

    [Fact]
    public void SuccessCleansOnlyScratchAndConsolidatesExtractedJars()
    {
        string run = PathFor("instances/20261230-012345-00000000");
        var server = Path.Combine(run, "server");
        string Write(string relative)
        {
            string path = Path.Combine(server, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "bytes");
            return path;
        }
        var lib = Write("libraries/example/core.jar");
        var core = Write("versions/1.20.1/paper.jar");
        var plugin = Write("plugins/ChatImage.jar");
        var world = Write("world/level.dat");
        var temp = Write("tmp/subdir/data.bin");
        ServerRuntime.CleanTemporaryFiles(server);
        Assert.True(File.Exists(temp));
        ServerRuntime.CleanTemporaryFiles(run);
        Assert.False(File.Exists(temp));
        Store.CompactExtracted(server);
        Assert.Equal("bytes", File.ReadAllText(world));
        File.WriteAllText(plugin, "changed");
        Assert.Equal("bytes", File.ReadAllText(lib));
        Assert.Equal("bytes", File.ReadAllText(core));
        if (OperatingSystem.IsWindows())
        {
            Assert.Single(Directory.GetFiles(Pool));
            Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(core, "change"));
            Assert.Throws<UnauthorizedAccessException>(() => File.WriteAllText(lib, "change"));
        }
    }

    [Fact]
    public void ConcurrentPublishersNeverOverwriteAnInstance()
    {
        if (!OperatingSystem.IsWindows()) return;
        var src = PathFor("src.jar");
        File.WriteAllText(src, "original");
        Parallel.For(0, 12, i => Store.Stage(src, PathFor($"{i}.jar"), "server.jar"));
        Assert.Single(Directory.GetFiles(Pool));
        File.WriteAllText(src, "other");
        Assert.ThrowsAny<IOException>(() => Store.Stage(src, PathFor("0.jar"), "server.jar"));
        for (int i = 0; i < 12; i++) Assert.Equal("original", File.ReadAllText(PathFor($"{i}.jar")));
    }

    public void Dispose() => root.Delete(true);
}
