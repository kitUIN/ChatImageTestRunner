using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Runner.Minecraft;

namespace Runner.Tests;

public sealed class LocalServerReceiptTests
{
    private const string Challenge = "lease-17";
    private static readonly string Installation = new('f', 64);
    private static readonly LocalServerProbe Probe = new("fabric", "1.20.1", "0.20.1", "", "", "", new('a', 64),
        Addon: new("Styled Chat", "", new('b', 64)));
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static byte[] Bytes(JsonNode value) => JsonSerializer.SerializeToUtf8Bytes(value, Json);

    private static JsonNode Receipt(LocalServerProbe probe, string? control = null)
    {
        bool hasMod = control != "G2";
        var addon = control == "G1" ? null : probe.Addon;
        object Launch(int round) => new
        {
            round, pid = 10 + round, port = 20100, version = probe.StatusName, protocol = probe.Protocol, marker = 41,
            previousLevel = round == 1 ? null : new string('c', 64), savedLevel = new string(round == 1 ? 'c' : 'd', 64),
            pluginDisabled = probe.PluginHash != null, exitCode = 0, signal = true, worldId = (string?)null,
            addonLoaded = addon == null ? null : (bool?)true,
            preventsChatReports = addon?.Name == "No Chat Reports" ? (bool?)true : null,
            addonReloaded = addon?.Name == "Styled Chat" ? (bool?)true : null,
            listener = new { pid = 10 + round, address = "127.0.0.1", port = 20100 }, released = true,
            classes = hasMod && probe.Bukkit == null && probe.Hybrid == null ? ServerRuntime.ExpectedClasses(probe.JavaMajor == 8) : [],
            channels = (object?)null, hybrid = probe.Hybrid?.Expected(probe.PluginHash != null, probe.HybridPluginOnly)
        };
        return JsonSerializer.SerializeToNode(new
        {
            id = "20261230-091243-abcdef0" + (control?[^1] ?? '0'), status = "PASS", probe.Loader,
            probe.Minecraft, probe.LoaderVersion, probe.Arclight, modHash = hasMod ? probe.ModHash : null,
            probe.PluginHash, probe.Bukkit, addon = addon?.Name, addonHash = addon?.Sha256, control,
            challenge = control == null ? Challenge : $"{Challenge}.{control}",
            installationHash = Installation, launches = new[] { Launch(1), Launch(2) }
        }, Json)!;
    }

    [Fact]
    public void ReceiptIsBoundToReleaseLeaseInstallationAndTwoCompleteLaunches()
    {
        var receipt = Receipt(Probe);
        var bytes = Bytes(receipt);
        Probe.VerifyReceipt(bytes, "PASS", Challenge, Installation);
        Assert.Throws<InvalidDataException>(() => Probe.VerifyReceipt(bytes, "PASS", "stale", Installation));
        Assert.Throws<InvalidDataException>(() => Probe.VerifyReceipt(bytes, "PASS", Challenge, new string('a', 64)));
        Assert.Throws<InvalidDataException>(() => (Probe with { ModHash = new('e', 64) }).VerifyReceipt(bytes, "PASS", Challenge));
        Assert.Throws<InvalidDataException>(() => Probe.VerifyReceipt(bytes, "PARTIAL", Challenge));
        void Reject(Action<JsonNode> edit)
        {
            var copy = receipt.DeepClone();
            edit(copy);
            Assert.Throws<InvalidDataException>(() => Probe.VerifyReceipt(Bytes(copy), "PASS", Challenge, Installation));
        }
        Reject(x => x["launches"]![1] = null);
        Reject(x => x["launches"]![1]!["marker"] = 1);
        Reject(x => x["launches"]![1]!["previousLevel"] = new string('a', 64));
        Reject(x => x["launches"]![1]!["listener"]!["pid"] = 4444);
        Reject(x => x["launches"]![1]!["listener"]!["address"] = "0.0.0.0");
        Reject(x => x["launches"]![1]!["protocol"] = 762);
        Reject(x => x["launches"]![1]!["exitCode"] = -1);
        Reject(x => x["launches"]![1]!["released"] = false);
        Reject(x => x["launches"]![1]!["classes"]![0] = "other.jar");
        Reject(x => x["launches"]![1]!["addonReloaded"] = false);
        Reject(x => x["launches"]![1]!["addonLoaded"] = false);
        Reject(x => x["extra"] = "unused");
        Reject(x => x["launches"]![1]!.AsObject().Remove("exitCode"));
        var duplicate = receipt.ToJsonString().Replace("\"status\":", "\"status\":\"PASS\",\"status\":");
        Assert.Throws<InvalidDataException>(() => Probe.VerifyReceipt(System.Text.Encoding.UTF8.GetBytes(duplicate),
            "PASS", Challenge));
    }

    [Fact]
    public void MissingAddonSignalCanOnlyProvePartial()
    {
        var probe = Probe with { Addon = new("No Chat Reports", "", new('c', 64)) };
        var receipt = Receipt(probe);
        receipt["status"] = "PARTIAL";
        receipt["launches"]![0]!["signal"] = false;
        receipt["launches"]![0]!["preventsChatReports"] = null;
        probe.VerifyReceipt(Bytes(receipt), "PARTIAL", Challenge);
        receipt["status"] = "PASS";
        Assert.Throws<InvalidDataException>(() => probe.VerifyReceipt(Bytes(receipt), "PASS", Challenge));
    }

    [Fact]
    public void K14RequiresAllThreeDistinctControlsAndBothAddonSignals()
    {
        var g1 = Receipt(Probe, "G1");
        var g2 = Receipt(Probe, "G2");
        var g3 = Receipt(Probe, "G3");
        var controls = new JsonObject
        {
            ["status"] = "PASS", ["challenge"] = Challenge, ["installationHash"] = Installation,
            ["groups"] = new JsonArray(g1, g2, g3)
        };
        void Verify() => Probe.VerifyControls(Bytes(controls), "PASS", Challenge, Installation);
        Verify();
        g2["modHash"] = Probe.ModHash;
        Assert.Throws<InvalidDataException>(Verify);
        g2["modHash"] = null;
        g2["launches"]![0]!["addonReloaded"] = false;
        Assert.Throws<InvalidDataException>(Verify);
        g2["launches"]![0]!["addonReloaded"] = true;
        g2["id"] = g1["id"]!.GetValue<string>();
        Assert.Throws<InvalidDataException>(Verify);
        controls["groups"]!.AsArray().RemoveAt(1);
        Assert.Throws<InvalidDataException>(Verify);
    }

    [Fact]
    public void K15RequiresReadyAndDisabledChannelAuditsFromTheSameWorld()
    {
        var probe = new LocalServerProbe("bukkit", "1.16.5", "#794", "", "", "", Probe.ModHash,
            Bukkit: new("Paper", "2.0.0", new('d', 64), new('b', 64)));
        var receipt = Receipt(probe);
        string world = Guid.NewGuid().ToString();
        JsonObject Audit(bool active) => new()
        {
            ["phase"] = active ? "ready" : "disabled", ["server"] = "Paper", ["present"] = "true",
            ["enabled"] = active ? "true" : "false", ["pluginVersion"] = "2.0.0",
            ["pluginClass"] = "io.github.kituin.chatimage.bukkit.ChatImagePlugin",
            ["pluginSource"] = "ChatImage-release.jar", ["incoming"] = active ? "[chatimage:v2_c2s]" : "[]",
            ["outgoing"] = active ? "[chatimage:v2_s2c]" : "[]", ["sender"] = active ? "true" : "false",
            ["receivers"] = active ? "1" : "0", ["senders"] = active ? "1" : "0", ["owned"] = active ? "1" : "0"
        };
        foreach (var launch in receipt["launches"]!.AsArray())
        {
            launch!["worldId"] = world;
            var ready = Audit(true);
            ready["world"] = world;
            ready["marker"] = "41";
            launch["channels"] = new JsonObject { ["ready"] = ready, ["disabled"] = Audit(false) };
        }
        probe.VerifyReceipt(Bytes(receipt), "PASS", Challenge);
        receipt["launches"]![1]!["channels"]!["disabled"]!["owned"] = "1";
        Assert.Throws<InvalidDataException>(() => probe.VerifyReceipt(Bytes(receipt), "PASS", Challenge));
    }

    [Fact]
    public void LegacyDriversRequireExactJavaAndClassOrigins()
    {
        var fabric = Probe with { Minecraft = "1.16.5", Addon = null };
        var forge = fabric with { Loader = "forge", LoaderVersion = "36.2.34" };
        var paper = fabric with { Loader = "bukkit", Bukkit = new("Paper", "2.0.0", "", "") };
        Assert.Equal(754, fabric.Protocol);
        Assert.Equal(17, fabric.JavaMajor);
        Assert.Equal(8, forge.JavaMajor);
        Assert.Equal(16, paper.JavaMajor);
        Assert.Throws<NotSupportedException>(() => (forge with { Arclight = true }).JavaMajor);
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllLines(path, ["[Loaded io.github.kituin.chatimage.ChatImage from modjar://chatimage]",
                "[Loaded io.github.kituin.chatimage.network.ChatImagePacket from modjar://chatimage]"]);
            Assert.Equal(ServerRuntime.ExpectedClasses(true), ServerRuntime.ReadLegacyClasses(path));
            File.AppendAllText(path, "[Loaded io.github.kituin.chatimage.ChatImage from modjar://other]\n");
            Assert.Throws<InvalidDataException>(() => ServerRuntime.ReadLegacyClasses(path));
            Assert.Throws<InvalidDataException>(() => LocalServerProbe.CheckNoChatImage(path));
            File.WriteAllText(path, "[class,load] java.lang.Object source: shared objects file\n");
            LocalServerProbe.CheckNoChatImage(path);
            File.AppendAllText(path, "[class,load] io.github.kituin.chatimage.ChatImage source: test.jar\n");
            Assert.Throws<InvalidDataException>(() => LocalServerProbe.CheckNoChatImage(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("Arclight", "1.20.4", "Whisper/1.0.4", "Fabric 0.15.11 / API 0.97.1+1.20.4", "fabric arclight/Whisper 1.20.4", 17)]
    [InlineData("Arclight", "1.21.1", "FeudalKings/1.0.1", "Fabric 0.16.14 / API 0.116.4+1.21.1", "fabric arclight/FeudalKings 1.21.1", 21)]
    [InlineData("Arclight", "1.20.4", "Whisper/1.0.4", "NeoForge 20.4.237", "neoforge arclight/Whisper 1.20.4", 17)]
    [InlineData("Arclight", "1.21.1", "FeudalKings/1.0.1", "NeoForge 21.1.192", "neoforge arclight/FeudalKings 1.21.1", 21)]
    [InlineData("Arclight", "1.16.5", "1.16/1.0.25", "Forge 36.2.39", "forge arclight 1.16.5", 8)]
    [InlineData("CatServer", "1.16.5", "23.05.26-1", "Forge 36.2.39", "forge 1.16.5", 8)]
    [InlineData("CatServer", "1.18.2", "23.05.26", "Forge 40.2.4", "forge 1.18.2", 17)]
    public void PinnedHybridRequiresExactCoreLoaderObserverAndDeployment(
        string server, string mc, string build, string platform, string statusName, int java)
    {
        Assert.False(HybridCore.Supports(server, mc, build, platform + ".1"));
        var core = Assert.IsType<HybridCore>(HybridCore.Match(server, mc, build, platform, "2.0.0"));
        var single = new LocalServerProbe(core.Loader, mc, core.LoaderVersion, "", "", "", Probe.ModHash,
            Arclight: server == "Arclight", Hybrid: core);
        var dual = single with { PluginHash = new string('d', 64) };
        Assert.Equal(statusName, single.StatusName);
        Assert.Equal(java, single.JavaMajor);
        var expected = core.Expected(true);
        var valid = new[] { expected.Header, "[HyObserver] " + expected.Query, "[HyObserver] " + expected.Stop };
        Assert.Equal(expected, core.Inspect(valid, true));
        Assert.Throws<InvalidDataException>(() => core.Inspect(valid, false));
        Assert.Throws<InvalidDataException>(() => core.Inspect(valid.Skip(1), true));
        Assert.Throws<InvalidDataException>(() => core.Inspect([.. valid, valid[2]], true));
        Assert.Throws<InvalidDataException>(() => core.Inspect([.. valid, "Force exiting"], true));
        Assert.Throws<InvalidDataException>(() => core.Inspect([valid[0], valid[1], valid[2].Replace("ownIn=0", "ownIn=1")], true));
        var one = Receipt(single);
        single.VerifyReceipt(Bytes(one), "PASS", Challenge, Installation);
        var both = Receipt(dual);
        dual.VerifyReceipt(Bytes(both), "PASS", Challenge, Installation);
        Assert.Throws<InvalidDataException>(() => single.VerifyReceipt(Bytes(both), "PASS", Challenge, Installation));
        both["launches"]![0]!["hybrid"]!["query"] = core.Expected(false).Query;
        Assert.Throws<InvalidDataException>(() => dual.VerifyReceipt(Bytes(both), "PASS", Challenge, Installation));
        one["launches"]![0]!["hybrid"]!["observerHash"] = new string('a', 64);
        Assert.Throws<InvalidDataException>(() => single.VerifyReceipt(Bytes(one), "PASS", Challenge, Installation));
    }

    [Fact]
    public void HybridPluginOnlyRequiresLifecycleWorldAndSingleRelease()
    {
        var core = HybridCore.Match("Arclight", "1.21.1", "FeudalKings/1.0.1", "Fabric 0.16.14 / API 0.116.4+1.21.1", "2.0.0")!;
        var dual = new LocalServerProbe(core.Loader, "1.21.1", core.LoaderVersion, "", "", "", Probe.ModHash,
            Arclight: true, PluginJar: "plugin.jar", PluginHash: new string('d', 64), Hybrid: core);
        var plugin = dual.AsHybridPlugin();
        Assert.True(plugin.HybridPluginOnly);
        Assert.Equal(dual.PluginJar, plugin.ModJar);
        Assert.Equal(dual.PluginHash, plugin.ModHash);
        Assert.Null(plugin.PluginJar);
        Assert.Null(plugin.PluginHash);
        Assert.DoesNotContain("fabric-api.jar", core.Files(true));
        Assert.Throws<InvalidDataException>(() => Probe.AsHybridPlugin());

        var world = Guid.NewGuid();
        var folder = Directory.CreateTempSubdirectory("K15-world-");
        try
        {
            File.WriteAllBytes(Path.Combine(folder.FullName, "uid.dat"), world.ToByteArray(bigEndian: true));
            Assert.Equal(world.ToString(), HybridCore.ReadWorldId(Path.Combine(folder.FullName, "level.dat")));
        }
        finally { folder.Delete(true); }
        var expected = core.Expected(false, true);
        var lines = new[] { expected.Header, "[HyObserver] " + expected.Initial, "[HyObserver] " + expected.Enabled,
            "[HyObserver] " + expected.Query, "[HyObserver] " + expected.BeforeDisable, "[HyObserver] " + expected.Stop };
        Assert.Equal(expected, core.Inspect(lines, false, true));
        Assert.Throws<InvalidDataException>(() => core.Inspect(lines.SkipLast(1), false, true));
        Assert.Throws<InvalidDataException>(() => core.Inspect(lines.Select(s => s.Replace("mod=false", "mod=true")), false, true));

        var receipt = Receipt(plugin);
        foreach (var launch in receipt["launches"]!.AsArray()) launch!["worldId"] = world.ToString();
        plugin.VerifyReceipt(Bytes(receipt), "PASS", Challenge, Installation);
        Assert.Throws<InvalidDataException>(() => dual.VerifyReceipt(Bytes(receipt), "PASS", Challenge, Installation));
        var second = receipt["launches"]![1]!;
        second["worldId"] = Guid.NewGuid().ToString();
        Assert.Throws<InvalidDataException>(() => plugin.VerifyReceipt(Bytes(receipt), "PASS", Challenge, Installation));
        second["worldId"] = world.ToString();
        second["hybrid"]!["stop"] = core.Expected(false, true, true).Stop;
        Assert.Throws<InvalidDataException>(() => plugin.VerifyReceipt(Bytes(receipt), "PASS", Challenge, Installation));
        receipt["status"] = "PARTIAL";
        second["signal"] = false;
        plugin.VerifyReceipt(Bytes(receipt), "PARTIAL", Challenge, Installation);
        second["hybrid"]!["stop"] = core.Expected(false, true, true).Stop.Replace("ownIn=0", "ownIn=1");
        Assert.Throws<InvalidDataException>(() => plugin.VerifyReceipt(Bytes(receipt), "PARTIAL", Challenge, Installation));
    }

    [Fact]
    public async Task ClosingWindowsJobStopsOnlyItsOwnedProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        // find.exe waits for EOF on the redirected input pipe. No JVM or interactive session required.
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "find.exe"), "\"pattern\"")
        {
            RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true
        };
        using var process = ProcessGuard.Start(start, out var guard);
        using (guard) Assert.False(process.HasExited);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(process.HasExited);
    }
}
