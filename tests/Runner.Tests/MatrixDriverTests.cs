using System.Text.Json;
using System.Text.Json.Nodes;
using Runner.Core;
using Runner.Services.Compatibility;
using Runner.Testing;

namespace Runner.Tests;

public sealed class MatrixDriverTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("Runner-drivers-");
    private const string Challenge = "0123456789abcdef0123456789abcdef";
    private static readonly string Fingerprint = new('f', 64);
    private static readonly MatrixItem Item = new("L05.K16.V03", "L05", "plugin", "1.19", "Leaves", "#1",
        "K16", "V03", null, [new('a', 64), new('b', 64)], "L4", "plugin", "Bukkit", "Fabric",
        "0.20.1", "Bukkit", "ChatImage", ["K16", "N01", "N02", "N03", "N04", "N05", "R01"],
        [], ["server.jar", "client.jar"], "");

    public void Dispose() => root.Delete(true);

    private static JsonNode Receipt()
    {
        string[] keys = ["environment", "events", "exit", "frame", "verified-N05", "verified-R01", .. Item.Checks];
        string[] assets = ["chart.png", "loop.gif", "chunks.gif"];
        var data = new
        {
            binding = new { Item.Id, itemHash = Protocol.Digest(Item), challenge = Challenge, fingerprint = Fingerprint },
            status = "PASS", Item.JarHashes, Item.Checks, Item.Controls,
            evidence = keys.ToDictionary(key => key, key => new
            {
                file = key == "frame" ? "frames/preview.png" : key + ".json", sha256 = Protocol.Digest(key)
            }),
            sessions = new[] { "N05", "R01" }.Select(through => new
            {
                through, world = Guid.NewGuid(), port = 4367, released = true, exitCode = 0,
                handshakesA = through == "N05" ? 1 : 3, handshakesB = 1, ownedChannels = 1,
                transfers = Enumerable.Range(0, through == "N05" ? 6 : 2).Select(i => new
                {
                    sender = i < 3 ? "A" : "B", receiver = i < 3 ? "B" : "A",
                    asset = through == "N05" ? assets[i % 3] : assets[2],
                    source = Protocol.Digest(through + i), cache = Protocol.Digest(through + i),
                    frames = 50, cycles = through == "N05" && i % 3 == 0 ? 0 : 2
                })
            })
        };
        return JsonSerializer.SerializeToNode(data, CompatPlan.Json)!;
    }

    private static void Verify(JsonNode data) =>
        MatrixDrivers.VerifyReceipt(Item, Challenge, JsonSerializer.SerializeToUtf8Bytes(data), "PASS", Fingerprint);

    [Fact]
    public void ReceiptBindsTheLeaseInstallationControlsAndEveryTransmission()
    {
        Verify(Receipt());
        void Reject(Action<JsonNode> corrupt)
        {
            var data = Receipt();
            corrupt(data);
            Assert.Throws<InvalidDataException>(() => Verify(data));
        }
        Reject(x => x["binding"]!["challenge"] = Guid.NewGuid().ToString("N"));
        Reject(x => x["binding"]!["itemHash"] = Protocol.Digest(Item with { Client = "V35" }));
        Reject(x => x["binding"]!["fingerprint"] = Protocol.Digest("other"));
        Reject(x => x["jarHashes"]![1] = new string('c', 64));
        Reject(x => x["checks"]!.AsArray().RemoveAt(1));
        Reject(x => x["checks"]![1] = "K16");
        Reject(x => x["controls"] = new JsonArray("G1"));
        Reject(x => x["evidence"]!["frame"]!["file"] = "../old.png");
        Reject(x => x["evidence"]!["verified-R01"] = x["evidence"]!["verified-N05"]!.DeepClone());
        Reject(x => x["sessions"]![1]!["world"] = x["sessions"]![0]!["world"]!.DeepClone());
        Reject(x => x["sessions"]![1]!["handshakesA"] = 1);
        Reject(x => x["sessions"]![0]!["transfers"]![3]!["sender"] = "A");
        Reject(x => x["sessions"]![0]!["transfers"]![2]!["cycles"] = 1);
        Reject(x => x["sessions"]![1]!["transfers"]![0]!["cache"] = new string('d', 64));
        Reject(x => x["sessions"]![0]!["released"] = false);
        Reject(x => x["sessions"]!.AsArray().RemoveAt(1));
        Assert.Throws<InvalidDataException>(() => Verify(new JsonObject { ["status"] = "PASS" }));
    }

    [Fact]
    public void K16HistoryPinsBothArtifactsAndDoesNotFallBackAfterInvalidNewerEvidence()
    {
        string MakeReport(DateTimeOffset now, string challenge)
        {
            var batch = Guid.NewGuid().ToString("N");
            var folder = MatrixJournal.Folder(root.FullName, batch);
            Directory.CreateDirectory(Path.Combine(folder, "receipts"));
            var plan = new MatrixPlan(Protocol.Digest("csv"), Protocol.Digest("manifest"), [Item]);
            var lease = new MatrixLease(batch, Item.Id, "test-worker", 1, challenge,
                new(Protocol.Digest(Item), Fingerprint, false));
            var receipt = Receipt();
            receipt["binding"]!["challenge"] = challenge;
            var proof = JsonSerializer.SerializeToUtf8Bytes(receipt);
            var running = new MatrixRow(Item.Id, "RUNNING", 1, Lease: lease, Started: now);
            var pass = running with { Status = "PASS", Ended = now.AddMinutes(1),
                Evidence = $"receipts/{challenge}.json", EvidenceHash = Protocol.Hash(proof) };
            var report = new MatrixResult(batch, "RUNNING", "", plan.PlanHash, plan.ManifestHash, now, now, 1, [running]);
            File.WriteAllBytes(Path.Combine(folder, pass.Evidence), proof);
            File.WriteAllText(Path.Combine(folder, "plan.json"), Protocol.Encode(new
                { version = 1, plan, release = "2.0.0", profileHash = Fingerprint, started = now }));
            File.WriteAllText(Path.Combine(folder, "results.jsonl"), Protocol.Encode(running) + "\n" + Protocol.Encode(pass) + "\n");
            var path = Path.Combine(folder, "summary.json");
            File.WriteAllText(path, Protocol.Encode(report));
            return path;
        }
        var queue = FilePath("queue.json");
        File.WriteAllText(queue, Protocol.Encode(new[] { new { id = Item.PlanId, Item.Client, mc = Item.Minecraft,
            Item.Server, Item.Build, loader = Item.ClientLoader, version = Item.ClientBuild,
            sha256 = Item.JarHashes[1], cases = new[] { "N05", "R01" } } }));
        var pins = FilePath("pins.json");
        var server = Item.JarHashes[0];
        File.WriteAllText(pins, JsonSerializer.Serialize(new { Bukkit = server }));
        var now = DateTimeOffset.UtcNow;
        var older = MakeReport(now, Challenge);
        var newer = MakeReport(now.AddHours(1), Guid.NewGuid().ToString("N"));
        K16History Compare() => K16History.Compare(queue, pins, [newer, older]);
        Assert.Null(Compare().Plan);
        Assert.Equal("PASS", Assert.Single(Compare().Decisions).Status);
        var changed = new string('c', 64);
        File.WriteAllText(pins, JsonSerializer.Serialize(new { Bukkit = server, V03 = changed }));
        var plan = Compare().Plan!;
        Assert.Equal(Item.Id, Assert.Single(plan.Items));
        Assert.Null(plan.ReuseBatch);
        Assert.Equal(changed, plan.Artifacts!["V03"]);
        Assert.Equal(server, plan.Artifacts["L05"]);
        File.WriteAllText(pins, JsonSerializer.Serialize(new { Bukkit = changed }));
        Assert.Equal("TARGET_CHANGED", Assert.Single(Compare().Decisions).Status);
        File.WriteAllText(pins, JsonSerializer.Serialize(new { Bukkit = server }));
        File.Delete(Directory.GetFiles(Path.Combine(Path.GetDirectoryName(newer)!, "receipts")).Single());
        Assert.Equal("UNVERIFIED", Assert.Single(Compare().Decisions).Status);
        Assert.Equal(Item.Id, Assert.Single(Compare().Plan!.Items));
        Assert.Throws<InvalidDataException>(() => K16History.Compare(queue, pins, [older, older]));
    }

    [Fact]
    public void OnlyTheVerifiedFirstSessionCanBeReportedAsPartialK16()
    {
        var partial = Receipt();
        partial["status"] = "PARTIAL";
        partial["sessions"]!.AsArray().RemoveAt(1);
        var checks = partial["checks"]!.AsArray();
        checks.RemoveAt(checks.Count - 1);
        checks.RemoveAt(0);
        var evidence = partial["evidence"]!.AsObject();
        foreach (string key in new[] { "K16", "R01", "verified-R01" }) evidence.Remove(key);
        void Read() => MatrixDrivers.VerifyReceipt(Item, Challenge, JsonSerializer.SerializeToUtf8Bytes(partial),
            "PARTIAL", Fingerprint);
        Read();
        Assert.Throws<InvalidDataException>(() => Verify(partial));
        checks.RemoveAt(0);
        evidence.Remove("N01");
        Assert.Throws<InvalidDataException>(Read);
    }

    private string FilePath(string name) => Path.Combine(root.FullName, name);

    private (string Registry, MatrixItem Task) Register(string executable, string script, int timeout = 15)
    {
        string code = FilePath("sample.py"), jar = FilePath("client.jar"), frame = FilePath("media.png");
        File.WriteAllText(code, script);
        File.WriteAllText(jar, "known product");
        File.WriteAllBytes(frame, MediaFrames.Generate("seed", "A", "sample", 1, "chart.png"));
        object Pin(string path) => new { path, sha256 = CompatPlan.Digest(path) };
        var task = Item with
        {
            Id = "V03.K01.V03", PlanId = "V03", Kind = "native", Case = "K01", Server = "Fabric",
            Layer = "L2", Deployment = "client", Checks = ["K01", "boot", "world", "chat"], Controls = ["G1", "G2", "G3"],
            Jars = ["client.jar"], JarHashes = [CompatPlan.Digest(jar)]
        };
        var driver = new
        {
            items = new[] { task.Id }, executable = Pin(executable), pythonScript = Pin(code), timeoutSeconds = timeout,
            inputs = new Dictionary<string, object> { ["client.jar"] = Pin(jar), ["frame"] = Pin(frame) }
        };
        var registry = FilePath("drivers.json");
        File.WriteAllText(registry, JsonSerializer.Serialize(new { version = 1, drivers = new[] { driver } }));
        return (registry, task);
    }

    [Fact]
    public void DriverIdentityDependsOnInputNamesAndBytesRatherThanInstallLocation()
    {
        var (path, task) = Register(Environment.ProcessPath!, "sample observer");
        var expected = new MatrixDrivers(path).Fingerprint(task);
        Assert.NotNull(expected);
        var registry = JsonNode.Parse(File.ReadAllText(path))!;
        var inputs = registry["drivers"]![0]!["inputs"]!.AsObject();
        var jar = inputs["client.jar"]!;
        inputs.Remove("client.jar");
        inputs.Add("client.jar", jar);
        File.Copy(FilePath("client.jar"), FilePath("other-location.jar"));
        jar["path"] = "other-location.jar";
        File.WriteAllText(path, registry.ToJsonString());
        Assert.Equal(expected, new MatrixDrivers(path).Fingerprint(task));
        inputs["another-name"] = inputs["frame"]!.DeepClone();
        inputs.Remove("frame");
        File.WriteAllText(path, registry.ToJsonString());
        Assert.NotEqual(expected, new MatrixDrivers(path).Fingerprint(task));
    }

    [Fact]
    public async Task PinsAreRecheckedAtLaunchAndBadInputsDoNotRun()
    {
        var (path, task) = Register(Environment.ProcessPath!, "never run");
        var drivers = new MatrixDrivers(path);
        Assert.NotNull(drivers.Fingerprint(task));
        Assert.Null(drivers.Fingerprint(task with { JarHashes = [new('a', 64)] }));
        Assert.Null(drivers.Fingerprint(Item));
        File.AppendAllText(FilePath("sample.py"), "modified");
        Assert.Null(new MatrixDrivers(path).Fingerprint(task));
        await Assert.ThrowsAsync<InvalidDataException>(() => drivers.RunAsync(task, Challenge, root.FullName, default));
        Assert.False(Directory.Exists(FilePath("instances")));
    }

    private static string? Python => OperatingSystem.IsWindows()
        ? (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(p => Path.Combine(p, "python.exe")).FirstOrDefault(p => File.Exists(p) &&
                !p.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)) : null;

    private const string Sample = """
        import json,sys,hashlib,shutil
        from pathlib import Path
        request=json.loads(Path(sys.argv[1]).read_bytes())
        item=request["item"]
        evidence={}
        for key in ["environment","events","exit","frame",*item["checks"],*item["controls"]]:
            path=Path(key+".png" if key=="frame" else key+".json")
            if key=="frame": shutil.copyfile(request["inputs"]["frame"],path)
            else: path.write_text(key)
            evidence[key]={"file":str(path),"sha256":hashlib.sha256(path.read_bytes()).hexdigest()}
        result=dict(binding=request["binding"],status="PASS",jarHashes=item["jarHashes"],
                    checks=item["checks"],controls=item["controls"],evidence=evidence)
        Path("receipt.json").write_text(json.dumps(result))
        """;

    [Fact]
    public async Task LaunchesIsolatedDriverAndRejectsModifiedEvidenceAndReuse()
    {
        if (Python is not { } python) return;
        var (registry, task) = Register(python, Sample);
        var drivers = new MatrixDrivers(registry);
        var bytes = await drivers.RunAsync(task, Challenge, root.FullName, default);
        MatrixDrivers.VerifyReceipt(task, Challenge, bytes, "PASS", drivers.Fingerprint(task)!);
        await Assert.ThrowsAsync<InvalidDataException>(() => drivers.RunAsync(task, Challenge, root.FullName, default));
        Register(python, Sample + "\nPath('G1.json').write_text('modified')");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new MatrixDrivers(registry).RunAsync(task, Guid.NewGuid().ToString("N"), root.FullName, default));
    }

    [Fact]
    public async Task CancellationAndTimeoutStopTheDriver()
    {
        if (Python is not { } python) return;
        var (path, task) = Register(python, """
            import sys,time,subprocess
            from pathlib import Path
            child=subprocess.Popen([sys.executable,"-I","-c","import time; time.sleep(15)"])
            Path("child.pid").write_text(str(child.pid))
            time.sleep(15)
            """, 1);
        var drivers = new MatrixDrivers(path);
        var error = await Assert.ThrowsAsync<TimeoutException>(() => drivers.RunAsync(task, Challenge, root.FullName, default)
            .WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("驱动超时", error.Message);
        var pid = int.Parse(File.ReadAllText(FilePath("instances/driver-" + Challenge + "/child.pid")));
        Assert.DoesNotContain(System.Diagnostics.Process.GetProcesses(), p => p.Id == pid);
        using var stop = new CancellationTokenSource(250);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            drivers.RunAsync(task, Guid.NewGuid().ToString("N"), root.FullName, stop.Token).WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
