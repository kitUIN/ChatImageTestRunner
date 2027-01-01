using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Runner.Build;
using Runner.Minecraft;
using Runner.Services;
using Runner.Services.Compatibility;
using Runner.Services.Suites;

namespace Runner.Tests;

public class CompatibilityTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("Runner-compat-");
    private const string Library = "io/github/kituin/ChatImageCode/";
    private const string Embedded = "META-INF/jarjar/ChatImageCode-2.0.0.jar";

    public void Dispose() => root.Delete(true);

    private static byte[] Zip(Dictionary<string, byte[]> files)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            foreach (var (name, value) in files)
            {
                using var stream = zip.CreateEntry(name).Open();
                stream.Write(value);
            }
        }
        return buffer.ToArray();
    }

    private static byte[] Mod(bool nested, bool logger = true, bool metadata = true)
    {
        var core = new Dictionary<string, byte[]> { ["chatimage/okhttp3/Client.class"] = [1] };
        foreach (var name in new[] { "IChatImageCodeLogger", "MessageParser", "protocol/V2", "protocol/Frame" })
            core[Library + name + ".class"] = [0xca, 0xfe, 0xba, 0xbe, .. Encoding.UTF8.GetBytes(Library + name)];
        if (!logger) core.Remove(Library + "IChatImageCodeLogger.class");
        var files = nested ? new Dictionary<string, byte[]>() : core;
        files["META-INF/mods.toml"] = "modId=\"chatimage\""u8.ToArray();
        files["io/github/kituin/chatimage/ChatImage.class"] = [0xca, 0xfe, 0xba, 0xbe, .. "io/github/kituin/chatimage/ChatImage"u8];
        if (nested)
        {
            files[Embedded] = Zip(core);
            if (metadata)
                files["META-INF/jarjar/metadata.json"] = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    jars = new[] { new { path = Embedded, identifier = new { group = "io.github.kituin",
                        artifact = "ChatImageCode" }, version = new { artifactVersion = "2.0.0" } } }
                });
        }
        return Zip(files);
    }

    private ReleaseCatalog Create(params (string Mc, byte[] Jar)[] jars)
    {
        var targets = new Dictionary<string, object>();
        string dir = root.CreateSubdirectory("2.0.0").FullName;
        foreach (var (mc, bytes) in jars)
        {
            string file = $"ChatImage-2.0.0+{mc}+forge.jar";
            File.WriteAllBytes(Path.Combine(dir, file), bytes);
            targets.Add("forge-" + mc, new { file = "forge/" + file, minecraft = mc, sha256 = ForgeArtifacts.Hash(bytes),
                input_sha256 = new string('0', 64) });
        }
        var path = Path.Combine(root.FullName, "builds.json");
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(new
            { version = "2.0.0", code_version = "2.0.0", protocol = 2, targets }));
        return new ReleaseCatalog(path);
    }

    [Fact]
    public async Task SuitePreservesBlockedRowsAndContinuesAfterAnInspectionFailure()
    {
        var release = Create(("1.18.2", Mod(false)), ("1.19", Mod(false)));
        File.AppendAllText(release.Inspect("forge-1.19").Path, "tampered");
        string path = Path.Combine(root.FullName, "plan.json");
        string csv = Path.Combine(root.FullName, "matrix.csv");
        string inventory = Path.Combine(root.FullName, "inventory.json");
        File.WriteAllText(inventory, "{}");
        File.WriteAllText(csv, "plan_id,kind,runtime_mc,server,build,screening,server_target,conditions,cases,client_refs\n" +
            "V09,native,1.20.1,Fabric,0.20.1,阻塞,仅 ChatImage,条件不足,K01,V09\n" +
            "P11,plugin,1.20.1,Paper,#196,候选,Bukkit,,K15,V09\n");
        var inputs = new SuiteInputs(Manifest: Path.Combine(root.FullName, "builds.json"), Inventory: inventory, Csv: csv);
        File.WriteAllText(path, """
            {"version":1,"name":"混合计划","tasks":[
              {"id":"old","kind":"inspect","targets":["forge-1.19"]},
              {"id":"matrix","kind":"compat","ids":["P11","V09"]},
              {"id":"native","kind":"compat","ids":["V09"]},
              {"id":"other","kind":"inspect","targets":["forge-1.18.2"]}
            ]}
            """);
        var suite = SuiteRun.Load(path, inputs, default);
        Assert.False(suite.NeedsController);
        Assert.Equal(2, suite.Tasks[1].Blocked);
        Assert.Equal("V09", Assert.Single(suite.Tasks[2].Items));
        string data = Path.Combine(root.FullName, "data");
        await using var host = new RunnerHost(data, deferController: true);
        var result = await suite.RunAsync(host, default);
        Assert.Equal("FAIL", result.Status);
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(new[] { "FAIL", "BLOCKED", "BLOCKED", "PASS" }, result.Tasks.Select(t => t.Status));
        Assert.Equal(3, result.Counts["BLOCKED"]);
        Assert.Contains("SHA-256", result.Tasks[0].Items.Single().Detail);
        Assert.Contains("条件不足", result.Tasks[1].Items[0].Detail);
        Assert.Equal("P11", result.Tasks[1].Items[1].Id);
        Assert.Equal(release.Inspect("forge-1.18.2").Sha256, result.Tasks[3].Items.Single().ReleaseSha256);
        Assert.Empty(host.Jobs);
        Assert.False(Directory.Exists(Path.Combine(data, "instances")));
        File.WriteAllText(path, File.ReadAllText(path).Replace("V09", "V99"));
        Assert.Throws<ArgumentException>(() => SuiteRun.Load(path, inputs, default));
        Assert.Single(Directory.GetDirectories(Path.Combine(data, "reports"), "suite-*"));
    }

    [Fact]
    public void InspectEnforcesBothSidesOfTheJarJarBoundary()
    {
        var release = Create(("1.18.2", Mod(false)), ("1.19", Mod(false)), ("1.19.2", Mod(true)));
        Assert.Equal(0, release.Check().Failed);
        Assert.Equal("expanded", release.Inspect("forge-1.18.2").Packaging);
        Assert.Equal("expanded", release.Inspect("forge-1.19").Packaging);
        Assert.Equal("nested", release.Inspect("forge-1.19.2").Packaging);
        Assert.Single(release.Check("forge-1.19").Results);
        Assert.Single(release.Check("../forge-1.19").Errors);
        File.AppendAllText(release.Inspect("forge-1.19").Path, "tampered");
        var report = release.Check();
        Assert.Equal(2, report.Passed);
        Assert.Contains("SHA-256", Assert.Single(report.Errors).Error);
    }

    [Fact]
    public void MatrixUsesThePlannedJarWithActualRuntimeAndBindsThirdPartyFiles()
    {
        var catalog = Create(("1.18.2", Mod(false)));
        var package = catalog.InspectJar("ChatImage-2.0.0+1.18.2+forge.jar");
        var java = root.CreateSubdirectory("jdk");
        File.WriteAllText(Path.Combine(java.FullName, "release"), "JAVA_VERSION=\"17.0.12\"");
        File.WriteAllBytes(Path.Combine(java.CreateSubdirectory("bin").FullName, "java.exe"), []);
        var libs = root.CreateSubdirectory("server/libraries/net/minecraftforge/forge/1.18.1-39.1.0");
        var bootstrap = Path.Combine(libs.FullName, "win_args.txt");
        File.WriteAllText(bootstrap, "fixture");
        var csv = Path.Combine(root.FullName, "plan.csv");
        var inventory = Path.Combine(root.FullName, "inventory.json");
        var addon = Path.Combine(root.FullName, "example.jar");
        File.WriteAllBytes(addon, [1, 2, 3]);
        File.WriteAllText(csv, "plan_id,kind,runtime_mc,server,build,screening,server_target,cases,client_refs,server_jar\n" +
            $"V33,native,1.18.1,Forge,39.1.0,候选,No Chat Reports 1.2.5,K14,V33,{Path.GetFileName(package.Path)}\n");
        File.WriteAllText(inventory, JsonSerializer.Serialize(new { V33 = new
        {
            server = "Forge", minecraft = "1.18.1", build = "39.1.0", runtime = "server", javaHome = "jdk",
            target = "No Chat Reports 1.2.5", addon = "example.jar", addonHash = ForgeArtifacts.Hash(File.ReadAllBytes(addon))
        }}));
        CompatItem Load() => Assert.Single(CompatPlan.Load(csv, Path.Combine(root.FullName, "builds.json"),
            inventory, null, default).Items);
        var first = Load();
        Assert.True(first.Runnable, first.Blocker);
        Assert.Equal("1.18.1", first.Probe!.Minecraft);
        Assert.Equal(package.Sha256, first.Probe.ModHash);
        File.AppendAllText(bootstrap, "changed");
        Assert.NotEqual(first.InstallationHash, Load().InstallationHash);
        File.AppendAllText(addon, "changed");
        Assert.Contains("摘要", Load().Blocker);
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "instances")));
    }

    [Fact]
    public void DetectsOldPackagesMissingLoggerAndUnregisteredCore()
    {
        var release = Create(("1.16.5", Mod(false, logger: false)), ("1.18.2", Mod(true)), ("1.19", Mod(true)),
            ("1.19.2", Mod(true, metadata: false)), ("1.19.3", Mod(false)));
        var report = release.Check();
        Assert.Empty(report.Results);
        Assert.Equal(5, report.Failed);
        Assert.Contains("IChatImageCodeLogger", report.Errors[0].Error);
        Assert.All(report.Errors.Skip(1).Take(2), e => Assert.Contains("直接合入", e.Error));
        using var token = new CancellationTokenSource();
        token.Cancel();
        Assert.Throws<OperationCanceledException>(() => release.Check(ct: token.Token));
    }

    [Fact]
    public async Task StatusDistinguishesMissingAndDisabledChatReportSignals()
    {
        static async Task<bool?> Read(string extra)
        {
            byte[] body = Encoding.UTF8.GetBytes("{\"version\":{\"name\":\"1.20.1\",\"protocol\":763}" + extra + "}");
            using var packet = new MemoryStream([(byte)(body.Length + 2), 0, (byte)body.Length, .. body]);
            return (await ServerEndpoint.ReadVersionAsync(packet, default)).PreventsChatReports;
        }
        Assert.Null(await Read(""));
        Assert.False(await Read(",\"preventsChatReports\":false"));
        Assert.True(await Read(",\"preventsChatReports\":true"));
    }

    [Theory]
    [InlineData("1.18.1", "forge arclight 1.18.1", 757)]
    [InlineData("1.18.2", "forge arclight 1.18.2", 758)]
    [InlineData("1.19.2", "forge arclight/Horn 1.19.2", 760)]
    [InlineData("1.19.3", "forge arclight/GreatHorn 1.19.3", 761)]
    [InlineData("1.19.4", "forge arclight/Executions 1.19.4", 762)]
    [InlineData("1.20.1", "forge arclight/Trials 1.20.1", 763)]
    [InlineData("1.20.2", "forge arclight/Net 1.20.2", 764)]
    public async Task ArclightStatusRequiresTheExactBranchAndProtocol(string mc, string name, int protocol)
    {
        var probe = new LocalServerProbe("forge", mc, "", "", "", "", "", Arclight: true);
        async Task<ServerVersion> Read(string advertisedName, int advertisedProtocol)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                { version = new { name = advertisedName, protocol = advertisedProtocol } });
            using var packet = new MemoryStream([(byte)(bytes.Length + 2), 0, (byte)bytes.Length, .. bytes]);
            return await ServerEndpoint.ReadVersionAsync(packet, default, probe.StatusName, probe.Protocol);
        }
        Assert.Equal(mc, (probe with { Arclight = false }).StatusName);
        Assert.Equal(new ServerVersion(name, protocol), await Read(name, protocol));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read($"forge arclight/Other {mc}", protocol));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(name, protocol + 1));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(name + ".1", protocol));
    }

    [Fact]
    public async Task LegacyStatusIsOnlyAcceptedWithTheChosenProfile()
    {
        static MemoryStream Packet()
        {
            byte[] body = "{\"version\":{\"name\":\"forge arclight 1.18.1\",\"protocol\":757}}"u8.ToArray();
            return new MemoryStream([(byte)(body.Length + 2), 0, (byte)body.Length, .. body]);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => ServerEndpoint.ReadVersionAsync(Packet(), default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ServerEndpoint.ReadVersionAsync(Packet(), default, "1.18.1", 757));
        var result = await ServerEndpoint.ReadVersionAsync(Packet(), default, "forge arclight 1.18.1", 757);
        Assert.Equal(757, result.Protocol);
    }

    [Fact]
    public async Task LocalCheckRequiresConsentAndRejectsUntrustedShapesBeforeCreatingAnInstance()
    {
        var probe = new LocalServerProbe("forge", "1.18.1", "39.1.0", "", "", "", "");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            probe.RunAsync(root.FullName, () => false, default));
        Assert.Throws<InvalidDataException>(() => (probe with { LoaderVersion = "../1.19" }).CheckInputs());
        Assert.Throws<InvalidDataException>(() => (probe with { PluginJar = "unused" }).CheckInputs());
        Assert.Throws<NotSupportedException>(() => (probe with { Minecraft = "1.5" }).CheckInputs());
        Assert.Empty(root.EnumerateFileSystemInfos());
    }
}
