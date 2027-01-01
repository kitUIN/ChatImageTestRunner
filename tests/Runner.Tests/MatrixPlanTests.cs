using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Runner.Core;
using Runner.Services.Compatibility;

namespace Runner.Tests;

public abstract class MatrixFixture : IDisposable
{
    protected readonly DirectoryInfo root = Directory.CreateTempSubdirectory("Runner-MatrixPlan-");
    protected string Csv => Path.Combine(root.FullName, "matrix.csv");
    protected string Manifest => Path.Combine(root.FullName, "release.json");
    protected const string Forge = "ChatImage-2.0.0+1.18.2+forge.jar";
    protected const string Bukkit = "ChatImage-2.0.0+1.16.5+bukkit.jar";
    protected const string Plan = """
        plan_id,kind,runtime_mc,server,build,platform,client_refs,screening,client_target,server_target,cases,conditions,server_jar
        P03,plugin,1.18.1,Paper,#216,Bukkit,V33|V01,候选,同 MC,ChatImage Bukkit 2.0.0 + TrChat,K15|K16|K13|K17,,ChatImage-2.0.0+1.16.5+bukkit.jar
        V01,native,1.18.1,Fabric,0.20.1,Fabric,V01,阻塞,Chat Heads,仅 ChatImage,K01|K02,"无稳定版,待核",ChatImage-2.0.0+1.18.1+fabric.jar
        V33,native,1.18.1,Forge,39.1.0,Forge,V33,候选,Chat Heads,No Chat Reports 1.2.5,K01|K02|K14|K03,,ChatImage-2.0.0+1.18.2+forge.jar
        V33A,hybrid,1.18.1,Arclight,1.18/1.0.1,Forge 39.1.2,V33,候选,A B,双装 + TrChat,K15|K16|K18|K17,,ChatImage-2.0.0+1.18.2+forge.jar | ChatImage-2.0.0+1.16.5+bukkit.jar
        """;

    protected MatrixFixture()
    {
        File.WriteAllText(Csv, Plan);
        var folder = root.CreateSubdirectory("2.0.0");
        var targets = new Dictionary<string, object>();
        foreach (var (loader, minecraft, file) in new[] { ("forge", "1.18.2", Forge), ("bukkit", "1.16.5", Bukkit) })
        {
            string path = Path.Combine(folder.FullName, file);
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                void Add(string name, byte[] bytes)
                {
                    using var stream = archive.CreateEntry(name).Open();
                    stream.Write(bytes);
                }
                void Class(string name) => Add(name + ".class", [0xca, 0xfe, 0xba, 0xbe, .. Encoding.UTF8.GetBytes(name)]);
                foreach (var name in new[] { "IChatImageCodeLogger", "MessageParser", "protocol/V2", "protocol/Frame" })
                    Class("io/github/kituin/ChatImageCode/" + name);
                Class("chatimage/okhttp3/Client");
                if (loader == "forge")
                {
                    Class("io/github/kituin/chatimage/ChatImage");
                    Add("META-INF/mods.toml", "modId=\"chatimage\""u8.ToArray());
                }
                else
                {
                    Class("io/github/kituin/chatimage/bukkit/ChatImagePlugin");
                    Add("plugin.yml", "main: io.github.kituin.chatimage.bukkit.ChatImagePlugin"u8.ToArray());
                }
            }
            targets[loader + "-" + minecraft] = new { file = loader + "/" + file, minecraft,
                input_sha256 = new string('a', 64), sha256 = Protocol.Hash(File.ReadAllBytes(path)) };
        }
        File.WriteAllBytes(Manifest, JsonSerializer.SerializeToUtf8Bytes(new
            { version = "2.0.0", code_version = "2.0.0", protocol = 2, targets }));
    }

    public void Dispose() => root.Delete(true);
}

public sealed class MatrixPlanTests : MatrixFixture
{
    private MatrixPlan Read(string? ids = null) => MatrixPlan.Load(Csv, Manifest, ids, default);

    [Fact]
    public void PluginRunsOncePerCoreAndSeparatesEveryClientIncludingBlockedReferences()
    {
        var plan = Read("p03");
        Assert.Equal(Protocol.Hash(File.ReadAllBytes(Csv)), plan.PlanHash);
        Assert.Equal(Protocol.Hash(File.ReadAllBytes(Manifest)), plan.ManifestHash);
        Assert.Equal(new[] { "P03", "P03.K16.V33", "P03.K16.V01", "P03.K13.V33", "P03.K13.V01",
            "P03.K17.V33", "P03.K17.V01" }, plan.Items.Select(i => i.Id));
        var server = Assert.Single(plan.Items, i => i.Checks.Contains("K15"));
        Assert.Equal("server", server.Case);
        Assert.Null(server.Client);
        Assert.Equal(new[] { Bukkit }, server.Jars);
        var branch = plan.Items[1];
        Assert.Equal(new[] { "K16", "N01", "N02", "N03", "N04", "N05", "R01" }, branch.Checks);
        Assert.Equal(new[] { Bukkit, Forge }, branch.Jars);
        Assert.Equal("39.1.0", branch.ClientBuild);
        Assert.Equal("1.18.1", branch.Minecraft);
        Assert.Equal(Protocol.Hash(File.ReadAllBytes(Path.Combine(root.FullName, "2.0.0", Forge))), branch.JarHashes[1]);
        Assert.Equal(new[] { Forge }, plan.Items[3].Jars); // K13 must not install a server-side V2 provider.
        Assert.All(plan.Items.Where(i => i.Client == "V01"), i => Assert.Contains("无稳定版,待核", i.Blocker));
        Assert.All(plan.Items.Where(i => i.Client != "V01"), i => Assert.Null(i.Blocker));
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "instances")));
    }

    [Fact]
    public void NativeAndHybridRetainTheirControlGroupsAndEmbeddedLoaderVersions()
    {
        var items = Read("V33A,V33").Items;
        Assert.Equal("V33", items[0].Id);
        Assert.Equal(items.Length, items.DistinctBy(i => i.Id).Count());
        Assert.All(items, i => Assert.Null(i.Blocker));
        var native = items.Where(i => i.Kind == "native").ToArray();
        Assert.Equal("L2", Assert.Single(native, i => i.Case == "single").Layer);
        Assert.Equal("L4", Assert.Single(native, i => i.Case == "network").Layer);
        Assert.Equal(new[] { "G1", "G2", "G3" }, Assert.Single(native, i => i.Case == "K14").Controls);
        var hybrid = items.Where(i => i.Kind == "hybrid").ToArray();
        Assert.All(hybrid.Where(i => i.Client != null), i => Assert.Equal("39.1.2", i.ClientBuild));
        Assert.Equal(new[] { Forge, Bukkit }, hybrid[0].Jars);
        Assert.Equal(new[] { Forge }, Assert.Single(hybrid, i => i.Case == "mod-server").Jars);
        Assert.Equal(new[] { Bukkit }, Assert.Single(hybrid, i => i.Case == "K15").Jars);
        Assert.Equal(new[] { "mod", "dual" }, Assert.Single(hybrid, i => i.Case == "K18").Controls);
        Assert.Equal(new[] { "plugin", "mod" }, hybrid.Where(i => i.Case == "K17").Select(i => i.Deployment));
    }

    [Fact]
    public void TamperedPackageBlocksOnlyTheBranchesThatActuallyNeedIt()
    {
        File.AppendAllText(Path.Combine(root.FullName, "2.0.0", Bukkit), "changed");
        var items = Read("P03,V33A").Items;
        Assert.All(items.Where(i => i.Jars.Contains(Bukkit) && i.Client != "V01"),
            i => Assert.Contains("SHA-256", i.Blocker));
        Assert.All(items.Where(i => !i.Jars.Contains(Bukkit) && i.Client != "V01"), i => Assert.Null(i.Blocker));
    }

    [Fact]
    public void MissingAddonCanNeverPassTheCombinedSessionButDoesNotHideTheModOnlyControl()
    {
        File.WriteAllText(Path.Combine(root.CreateSubdirectory("jdk").FullName, "release"), "JAVA_VERSION=\"17.0.12\"");
        File.WriteAllBytes(Path.Combine(root.CreateSubdirectory("jdk/bin").FullName, "java.exe"), []);
        var forge = root.CreateSubdirectory("runtime/libraries/net/minecraftforge/forge/1.18.1-39.1.0");
        File.WriteAllText(Path.Combine(forge.FullName, "win_args.txt"), "fixture");
        string inventory = Path.Combine(root.FullName, "inventory.json");
        File.WriteAllText(inventory, """
            {"V33":{"minecraft":"1.18.1","server":"Forge","build":"39.1.0","runtime":"runtime","javaHome":"jdk",
              "target":"old version","addon":"missing.jar","addonHash":"stale"}}
            """);
        var runtime = new MatrixRuntime(new(Csv, Manifest, inventory), "V33", false, default);
        Assert.Equal(1, runtime.Ready);
        Assert.Contains("共装", runtime.Missing["V33"]);
        Assert.DoesNotContain("V33.mod-server", runtime.Missing.Keys);
        Assert.Contains("V33.K14", runtime.Missing.Keys);
        Assert.False(Assert.Single(CompatPlan.Load(Csv, Manifest, inventory, "V33", default).Items).Runnable);
    }

    [Theory]
    [InlineData("V33|V01", "V33|V33")]
    [InlineData("V33|V01", "V33|V99")]
    [InlineData("1.18.1,Paper", "1.18.2,Paper")]
    [InlineData("K01|K02", "K01|K07")]
    [InlineData("K01|K02", "K01|K16")]
    [InlineData("K01|K02", "K01|K01")]
    [InlineData("Forge 39.1.2", "Fabric 39.1.2")]
    [InlineData("V33A,hybrid", "V33,hybrid")]
    [InlineData("plan_id,kind", "plan_id,plan_id")]
    public void RejectsInvalidPlanBeforeFiltering(string original, string replacement)
    {
        File.WriteAllText(Csv, Plan.Replace(original, replacement));
        Assert.Throws<InvalidDataException>(() => Read("V33"));
    }

    [Theory]
    [InlineData("P03,")]
    [InlineData("P03,p03")]
    [InlineData("V99")]
    public void RejectsAmbiguousOrUnknownSelections(string ids) => Assert.Throws<ArgumentException>(() => Read(ids));
}
