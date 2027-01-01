using System.Runtime.InteropServices;
using System.Text;
using Runner.Core;
using Runner.Minecraft;
using Runner.Services.Compatibility;
using Runner.Worker;

namespace Runner.Tests;

public sealed class ManagedJavaTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("Runner-Java-");
    private VerifiedCache Objects => new(root.CreateSubdirectory("objects").FullName);
    private string Pool => Path.Combine(root.FullName,"private");
    private string Work => Path.Combine(root.FullName,Guid.NewGuid().ToString("N"),"env");

    private RuntimeFile FileEntry(string path, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var sha = Protocol.Hash(bytes);
        if (!File.Exists(Objects.Location(sha))) File.WriteAllBytes(Objects.Location(sha),bytes);
        return new RuntimeFile(path,sha,bytes.Length);
    }

    private RuntimeFile[] Java(string alias="j17", string config="test") =>
    [
        FileEntry(alias+"/release","JAVA_VERSION=\"17\""),
        FileEntry(alias+"/bin/java.exe","fixture"),
        FileEntry(alias+"/conf/properties",config),
        FileEntry(alias+"/lib/empty","")
    ];

    private async Task<string> Stage(RuntimeFile[] files)
    {
        using var session = new ManagedJava();
        await session.StageAsync(files,Objects,Pool,Work,default);
        return session.Homes["j17"];
    }

    [Fact]
    public async Task CanonicalWholeTreeIdentityExcludesAliasWorkAndOtherFiles()
    {
        var tree = Java();
        var mod = FileEntry("mods/product.jar","release");
        string home = await Stage(tree);
        using var session = new ManagedJava();
        var rest = await session.StageAsync([mod,..Java("server-jdk"),..tree.Reverse()],Objects,Pool,Work,default);
        Assert.Equal(mod,Assert.Single(rest));
        Assert.Equal(home,session.Homes["j17"]);
        Assert.Equal(home,session.Homes["server-jdk"]);
        Assert.True(Protocol.IsSha(Path.GetFileName(home)));
        Assert.NotEqual(home,await Stage(Java(config:"changed")));
        Assert.NotEqual(home,await Stage(tree[..^1]));
        Assert.NotEqual(home,await Stage([..tree[..^1],FileEntry("j17/lib/renamed","")]));
        Assert.ThrowsAny<IOException>(()=>File.OpenWrite(Path.Combine(home,"bin/java.exe")).Dispose());
    }

    [Fact]
    public async Task ConcurrentColdStartsPublishOneWholePrivateTree()
    {
        var files = Java();
        var starts = await Task.WhenAll(Enumerable.Range(0,6).Select(_=>Stage(files)));
        Assert.Single(starts.Distinct());
        Assert.Single(Directory.EnumerateDirectories(Pool));
        File.WriteAllText(Objects.Location(files[1].Sha256),"changed");
        Assert.Equal("fixture",File.ReadAllText(Path.Combine(starts[0],"bin/java.exe")));
    }

    [Theory]
    [InlineData("extra")]
    [InlineData("hidden")]
    [InlineData("folder")]
    [InlineData("missing")]
    [InlineData("changed")]
    [InlineData("symlink")]
    [InlineData("hardlink")]
    public async Task WarmTreeRejectsAnyDeviation(string fault)
    {
        if (fault=="hardlink" && !OperatingSystem.IsWindows()) return;
        var files = Java();
        var home = await Stage(files);
        var exe = Path.Combine(home,"bin/java.exe");
        var extra = Path.Combine(home,"bin/extra.dll");
        var alias = Path.Combine(root.FullName,"alias");
        switch (fault)
        {
            case "extra": File.WriteAllText(extra,""); break;
            case "hidden": File.WriteAllText(extra,""); File.SetAttributes(extra,FileAttributes.Hidden); break;
            case "folder": Directory.CreateDirectory(Path.Combine(home,"empty")); break;
            case "missing": File.Delete(exe); break;
            case "changed": File.WriteAllText(exe,"another"); break;
            case "symlink":
                File.Delete(exe);
                File.CreateSymbolicLink(exe,Objects.Location(files[1].Sha256));
                break;
            case "hardlink": Assert.True(CreateHardLinkW(alias,exe,IntPtr.Zero)); break;
        }
        await Assert.ThrowsAsync<InvalidDataException>(()=>Stage(files));
        Assert.Equal("fixture",File.ReadAllText(Objects.Location(files[1].Sha256)));
    }

    [Fact]
    public async Task AncestorLinkAndMixedCaseAliasesAreRejected()
    {
        var files = Java();
        await Assert.ThrowsAsync<InvalidDataException>(()=>Stage([..files,FileEntry("J17/extra","")]));
        var external = root.CreateSubdirectory("external");
        var link = Path.Combine(root.FullName,"linked");
        Directory.CreateSymbolicLink(link,external.FullName);
        try
        {
            using var session = new ManagedJava();
            await Assert.ThrowsAsync<InvalidDataException>(()=>session.StageAsync(files,Objects,
                Path.Combine(link,"pool"),Work,default));
            Assert.Empty(external.GetFileSystemInfos());
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public async Task LongPoolFallsBackToVerifiedShortWorkspaceWithoutTruncatingDigest()
    {
        using var session = new ManagedJava();
        var work = Work;
        await session.StageAsync(Java(),Objects,Path.Combine(Pool,new string('a',180)),work,default);
        Assert.Equal(Path.Combine(work,"j17"),session.Homes["j17"]);
        Assert.True(session.Longest < 250);
        Assert.False(Directory.Exists(Pool));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link,string existing,IntPtr reserved);
    public void Dispose() => root.Delete(true);
}
