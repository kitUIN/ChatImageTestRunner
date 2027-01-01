using System.Text.Json;
using Runner.Core;
using Runner.Minecraft;
using Runner.Services.Compatibility;

namespace Runner.Tests;

public class ManagedCatalogTests : MatrixFixture
{
    [Fact]
    public void NewClientDoesNotChangeTheK16ReplayAdapter()
    {
        Assert.Equal("0f0901f96367799619eb06be09753bfde5f6833b52de7eec13aecaea4a82316b",ManagedEnvironment.LegacyHash);
        Assert.NotEqual(ManagedEnvironment.LegacyHash,ManagedEnvironment.AdapterHash);
        Assert.Contains("fabric_client.py",ManagedEnvironment.Adapter.Keys);
        Assert.DoesNotContain("fabric_client.py",ManagedEnvironment.LegacyAdapter.Keys);
    }

    private MatrixInputs Native()
    {
        var java = root.CreateSubdirectory("jdk");
        File.WriteAllText(Path.Combine(java.CreateSubdirectory("bin").FullName,"java.exe"),"dummy-nonexec");
        File.WriteAllText(Path.Combine(java.FullName,"release"),"JAVA_VERSION=\"17.0.12\"");
        var runtime = root.CreateSubdirectory("server");
        File.WriteAllText(Path.Combine(runtime.FullName,"eula.txt"),"must not be copied");
        File.WriteAllText(Path.Combine(runtime.FullName,"old.bat"),"old");
        File.WriteAllText(Path.Combine(runtime.CreateSubdirectory("world").FullName,"level.dat"),"irrelevant");
        var bootstrap = runtime.CreateSubdirectory("libraries/net/minecraftforge/forge/1.18.1-39.1.0");
        File.WriteAllText(Path.Combine(bootstrap.FullName,"win_args.txt"),"test");
        var addon = Path.Combine(root.FullName,"ncr.jar");
        File.WriteAllText(addon,"addon");
        var inventory = Path.Combine(root.FullName,"inventory.json");
        File.WriteAllText(inventory,Protocol.Encode(new Dictionary<string,object> {
            ["V33"] = new { server="Forge", minecraft="1.18.1", build="39.1.0", runtime=runtime.FullName,
                javaHome=java.FullName,target="No Chat Reports 1.2.5",addon,addonHash=CompatPlan.Digest(addon) }
        }));
        return new(Csv,Manifest,inventory);
    }

    [Fact]
    public async Task InstallerStagesNativeAndControlGroupsWithoutImportingWorldsOrConsent()
    {
        var inputs=Native();
        var plan=new ManagedPlan(2,"test",["V33","V33.mod-server","V33.K14","V33.K03.V33"]);
        var directory=Path.Combine(root.FullName,"pack");
        var exported=ManagedCatalog.Export(inputs,plan,directory,default);
        Assert.True(exported.Profiles.Length==3,Protocol.Encode(exported.Missing));
        Assert.Equal(["V33","V33.mod-server","V33.K14"],exported.Profiles);
        Assert.Equal("V33.K03.V33",Assert.Single(exported.Missing).Key);
        Assert.Throws<IOException>(()=>ManagedCatalog.Export(inputs,plan,directory,default));
        var rt=MatrixRuntime.Open(plan,exported.Catalog,default);
        Assert.Equal(3,rt.Ready);
        var env=rt.EnvironmentPack!;
        foreach (var id in exported.Profiles)
        {
            var cap=rt.Capabilities[id];
            var item=rt.Items[id];
            var spec=cap.Reconstruct(item,rt.Release);
            var stage=root.CreateSubdirectory(id).FullName;
            await env.PrepareAsync(root.FullName,stage,item,env.Index.Profiles[id],default);
            var home=Path.Combine(stage,"env");
            var probe=spec with {
                JavaHome=Path.Combine(home,"j17"),Installation=Path.Combine(home,"server"),
                ModJar=Path.Combine(home,"mods",Forge),Addon=spec.Addon==null ? null :
                    spec.Addon with { Jar=Path.Combine(home,"addon","ncr.jar") }
            };
            Assert.Equal(cap.Fingerprint,probe.InspectInstallation(default));
            Assert.False(File.Exists(Path.Combine(home,"server","eula.txt")));
            Assert.False(File.Exists(Path.Combine(home,"server","old.bat")));
            Assert.False(Directory.Exists(Path.Combine(home,"server","world")));
            Assert.Equal(id!="V33.mod-server",File.Exists(Path.Combine(home,"addon","ncr.jar")));
        }
    }

    [Fact]
    public async Task WarmPreparationRechecksLargeFilesAndRejectsLinkedDestinations()
    {
        var inputs = Native();
        var original = Path.Combine(root.FullName, "jdk/bin/java.exe");
        var bytes = new byte[256 * 1024 + 17];
        new Random(33).NextBytes(bytes);
        File.WriteAllBytes(original, bytes);
        var plan = new ManagedPlan(2, "warm-cache", ["V33"]);
        var catalog = ManagedCatalog.Export(inputs, plan, Path.Combine(root.FullName, "catalog"), default);
        var runtime = MatrixRuntime.Open(plan, catalog.Catalog, default);
        var pack = runtime.EnvironmentPack!;
        var dir = Path.Combine(root.FullName, "state");
        Task Prepare(string work) => pack.PrepareAsync(dir, work, runtime.Items["V33"], pack.Index.Profiles["V33"], default);
        var first = root.CreateSubdirectory("first").FullName;
        await Prepare(first);
        var cached = Path.Combine(dir, "objects", Protocol.Hash(bytes));
        var damaged = bytes.ToArray();
        damaged[^1] ^= 1;
        // Replace the name so the test never writes through a shared hard link.
        File.Delete(cached);
        File.WriteAllBytes(cached, damaged);
        var second = root.CreateSubdirectory("second").FullName;
        await Prepare(second);
        Assert.Equal(bytes, File.ReadAllBytes(cached));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(second, "env/j17/bin/java.exe")));
        using var stats = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(second, "files.json")));
        Assert.Equal(0, stats.RootElement.GetProperty("missing").GetInt32());

        var third = root.CreateSubdirectory("third");
        var outside = root.CreateSubdirectory("outside");
        var link = Path.Combine(third.CreateSubdirectory("env").FullName, "j17");
        Directory.CreateSymbolicLink(link, outside.FullName);
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => Prepare(third.FullName));
            Assert.Empty(outside.GetFileSystemInfos());
            Assert.False(File.Exists(Path.Combine(third.FullName, "files.json")));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public async Task ImportsSeedsAndLocalCatalogsShareCachedBytesAndKeepGameWorkspacesPrivate()
    {
        if (!OperatingSystem.IsWindows()) return;
        var inputs = Native();
        var plan = new ManagedPlan(2, "sharing", ["V33"]);
        string PathFor(string path) => Path.Combine(root.FullName, ".local", path);
        var seed = root.CreateSubdirectory("jdk/bin");
        var original = Path.Combine(seed.FullName, "java.exe");
        var bytes = new byte[128 * 1024];
        File.WriteAllBytes(original, bytes);
        var sha = Protocol.Hash(bytes);
        var first = ManagedCatalog.Export(inputs, plan, PathFor("catalog-a"), default);
        var second = ManagedCatalog.Export(inputs, plan, PathFor("nested/catalog-b"), default);
        Assert.Equal(first.Sha256, second.Sha256);
        var entry = PathFor("catalog-a/objects/" + sha);
        var id = RuntimeFileStoreTests.Identity(entry);
        Assert.Equal(id, RuntimeFileStoreTests.Identity(PathFor("nested/catalog-b/objects/" + sha)));
        Assert.NotEqual(id, RuntimeFileStoreTests.Identity(original));

        var runtime = MatrixRuntime.Open(plan, first.Catalog, default);
        var pack = runtime.EnvironmentPack!;
        foreach (var batch in new[] { "local", "seeded" })
        {
            var dir = PathFor(batch + "/state");
            var work = PathFor(batch + "/work");
            await pack.PrepareAsync(dir, work, runtime.Items["V33"], pack.Index.Profiles["V33"], default,
                roots: batch == "seeded" ? [seed.FullName] : null);
            Assert.Equal(id, RuntimeFileStoreTests.Identity(Path.Combine(dir, "objects", sha)));
            var live = Path.Combine(work, "env/j17/bin/java.exe");
            Assert.NotEqual(id, RuntimeFileStoreTests.Identity(live));
            File.WriteAllText(live, "instance only");
        }
        File.WriteAllText(original, "new installation");
        Assert.Equal(bytes, File.ReadAllBytes(entry));
    }

    [Fact]
    public void NativeAndHybridUseDeploymentSpecificPrerequisites()
    {
        MatrixPlan Resolve(string id)=>MatrixRuntime.Resolve(new(2,"test",[id]),Csv,Manifest,default);
        Assert.Equal(["V33.mod-server","V33.network.V33"],Resolve("V33.network.V33").Items.Select(i=>i.Id));
        Assert.Equal(["V33","V33.K03.V33"],Resolve("V33.K03.V33").Items.Select(i=>i.Id));
        Assert.Equal(["V33A.K15","V33A.K16.V33"],Resolve("V33A.K16.V33").Items.Select(i=>i.Id));
        Assert.Equal(["V33A","V33A.mod-server","V33A.K18.V33"],Resolve("V33A.K18.V33").Items.Select(i=>i.Id));
        Assert.Equal(["P03.K13.V33"],Resolve("P03.K13.V33").Items.Select(i=>i.Id));
        var plan=Resolve("V33A.K18.V33");
        var pinned=new ManagedPlan(2,"test",["V33A.K18.V33"],Products:MatrixRuntime.ProductPins(plan.Items),CsvSha256:plan.PlanHash);
        Assert.Equal(3,MatrixRuntime.Resolve(pinned,Csv,Manifest,default).Items.Length);
        pinned.Products![Bukkit]=new('a',64);
        Assert.Throws<InvalidDataException>(()=>MatrixRuntime.Resolve(pinned,Csv,Manifest,default));
    }

    [Fact]
    public void PluginOnlyForgeObserverRequiresExactCoreAndDoesNotInvalidateOldDualReceipts()
    {
        Assert.NotNull(HybridCore.Plugin("Arclight","1.18.1","1.18/1.0.1","Forge 39.1.2","2.0.0"));
        Assert.Null(HybridCore.Plugin("Arclight","1.18.1","1.18/1.0.1","Forge 39.1.0","2.0.0"));
        Assert.Null(HybridCore.Match("Arclight","1.18.1","1.18/1.0.1","Forge 39.1.2","2.0.0"));
        Assert.Null(HybridCore.Plugin("Mohist","1.18.1","1.18/1.0.1","Forge 39.1.2","2.0.0"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ArchiveMustContainEachOriginalK14Receipt(bool tamper)
    {
        string folder = root.CreateSubdirectory("workspace").FullName;
        var groups = new[] {new {id="first"},new {id="second"},new {id="third"}};
        var lease = new MatrixLease(new('f',32),"V33.K14","local",1,Guid.NewGuid().ToString("N"),
            new(new('a',64),new('b',64),true));
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new {groups});
        File.WriteAllBytes(Path.Combine(folder,"controls.json"),bytes);
        foreach(var group in groups)
        {
            var sub=Directory.CreateDirectory(Path.Combine(folder,"instances",group.id));
            File.WriteAllText(Path.Combine(sub.FullName,"server-check.json"),
                tamper && group.id=="third" ? "{}" : Protocol.Encode(group));
        }
        var archive=MatrixArchive.Pack(root.FullName,lease,folder,null);
        void Verify()=>MatrixArchive.Verify(root.FullName,lease,archive,bytes);
        if (tamper) Assert.Throws<InvalidDataException>(Verify);
        else Verify();
    }
}
