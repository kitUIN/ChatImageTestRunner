using System.Text.Json;
using Runner.Core;
using Runner.Network;
using Runner.Services;
using Runner.Services.Compatibility;
using Runner.Services.Suites;

namespace Runner.Tests;

public sealed class MatrixCoordinatorTests : MatrixFixture
{
    private sealed class TestTime : TimeProvider
    {
        private DateTimeOffset utc = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => utc;
        public void Advance(int seconds) => utc = utc.AddSeconds(seconds);
    }

    private readonly TestTime clock = new();
    private MatrixRuntime Runtime(string ids = "V33") => new(new(Csv, Manifest), ids, true, default);
    private MatrixCoordinator Create(MatrixRuntime rt, string? resume = null, int retries = 1, int timeout = 600) =>
        new(root.FullName, rt, new(2, retries, 4, timeout, 30), true, resume, clock: clock);
    private static MatrixPoll Advertise(MatrixRuntime rt) =>
        new(rt.Plan.PlanHash, rt.Plan.ManifestHash, rt.Items.ToDictionary(pair => pair.Key, pair =>
            new MatrixCapability(Protocol.Digest(pair.Value), new('a', 64), false)), ["L3"], new(16, 1, 32000, 64000));

    private static MatrixReturn Return(MatrixRuntime rt, MatrixLease lease, string status = "PASS")
    {
        var item = rt.Items[lease.Id];
        string[] checks = status == "PASS" ? item.Checks : [item.Checks[0]];
        string[] files = ["environment", "events", "exit", .. checks];
        var receipt = new
        {
            binding = new { item.Id, itemHash = Protocol.Digest(item), lease.Challenge, lease.Runtime.Fingerprint },
            status, item.JarHashes, checks, item.Controls,
            evidence = files.ToDictionary(f => f, f => new { file = f + ".txt", sha256 = Protocol.Digest(f) })
        };
        return new(status, "ignored", JsonSerializer.SerializeToUtf8Bytes(receipt, CompatPlan.Json));
    }

    private static MatrixLease Start(MatrixCoordinator coordinator, MatrixRuntime rt, string node = "first")
    {
        var lease = coordinator.Exchange(node, new("poll", Advertise(rt))).Lease!;
        Assert.NotNull(lease);
        Assert.Equal("continue", coordinator.Exchange(node, new("start", Lease: lease)).Action);
        return lease;
    }

    [Fact]
    public void RequiredRemotePreventsLocalFallbackAndPausesWithoutChargingAnAttempt()
    {
        var rt = Runtime("P03,V33");
        var settings = new MatrixSettings(DiscoverySeconds:5,RequireRemote:true);
        var coordinator = new MatrixCoordinator(root.FullName,rt,settings,true,clock:clock);
        Assert.Equal("wait",coordinator.Exchange("local",new("poll",Advertise(rt))).Action);
        Assert.Equal("wait",coordinator.Exchange("paired",new("poll",Advertise(rt) with {Layers=[]})).Action);
        clock.Advance(6);
        var result = coordinator.Tick(_=>null)!;
        Assert.Equal("PAUSED",result.Status);
        Assert.All(result.Rows,r=>Assert.Equal(0,r.Attempts));
        Assert.Contains("REMOTE_REQUIRED",File.ReadAllText(Path.Combine(MatrixJournal.Folder(root.FullName,result.Batch),"ai.json")));
        Assert.Equal("PAUSED",MatrixResult.Read(root.FullName,result.Batch,true).Status);
        Assert.Throws<ArgumentException>(()=>new MatrixCoordinator(root.FullName,rt,settings,false,clock:clock));
    }

    [Fact]
    public void RequiredRemoteWaitsForStartAndFencesLocalAdmissionAfterSignalLoss()
    {
        var rt = Runtime("P03,V33,V33A");
        var coordinator = new MatrixCoordinator(root.FullName,rt,new(3,DiscoverySeconds:5,RequireRemote:true),true,clock:clock);
        var offer = coordinator.Exchange("remote",new("poll",Advertise(rt))).Lease!;
        Assert.Equal("wait",coordinator.Exchange("local",new("poll",Advertise(rt))).Action);
        Assert.Equal("continue",coordinator.Exchange("remote",new("start",Lease:offer)).Action);
        var local = Start(coordinator,rt,"local");
        Assert.NotEqual(offer.Id,local.Id);
        clock.Advance(61);
        var result = coordinator.Tick(_=>null)!;
        Assert.Equal("PAUSED",result.Status);
        Assert.Contains("REMOTE_LOST",coordinator.PauseReason);
        Assert.Equal(2,result.Counts["CANCELLED"]);
        Assert.Equal(1,result.Counts["NOT_RUN"]);
    }

    [Fact]
    public void BusyRemotePollsKeepLocalClientSessionAliveWithoutGrantingAnotherLease()
    {
        var rt = new MatrixRuntime(new(Csv,Manifest),"P03.K16.V33,P03.K13.V33",false,default);
        var coordinator = new MatrixCoordinator(root.FullName,rt,
            new(Strict:true, DiscoverySeconds:150,RequireRemote:true),true,clock:clock);
        var full = Advertise(rt) with { Layers=["L3","L4"] };
        var server = coordinator.Exchange("remote",new("poll",full)).Lease!;
        Assert.Equal("P03",server.Id);
        coordinator.Exchange("remote",new("start",Lease:server));
        coordinator.Exchange("remote",new("finish",Lease:server,Result:Return(rt,server)));
        var local = coordinator.Exchange("local",new("poll",full)).Lease!;
        Assert.Equal("P03.K16.V33",local.Id);
        coordinator.Exchange("local",new("start",Lease:local));
        var pressure = full with
        {
            Layers = ["L3"], Capabilities = new() { [server.Id] = server.Runtime },
            Resources = new(16,4.5,9699,354426,new("test",20,4096,3363)),
            Health = new(true,true,true,true,8192,[17],["server","K16"],[],
                new() { ["L4"] = "可用内存不足" },[],[])
        };
        var budget = new MatrixBudget();
        Assert.NotNull(budget.Limit(rt.Items[local.Id],pressure.Resources,0,8,0,
            pressure.Resources.FreeMb - budget.ReserveMemory,pressure.Resources.DiskMb - budget.ReserveDisk));
        for (int i=0; i<6; ++i)
        {
            clock.Advance(30);
            var poll = i%2 == 0 ? pressure : pressure with { Layers=[],Capabilities=[] };
            Assert.Equal("wait",coordinator.Exchange("remote",new("poll",poll)).Action);
            Assert.Equal("continue",coordinator.Exchange("local",new("heartbeat",Lease:local)).Action);
            Assert.Null(coordinator.Tick(_=>null));
            Assert.NotNull(coordinator.NodeStatus("remote"));
            Assert.Null(coordinator.PauseReason);
        }
        var next = coordinator.Exchange("remote",new("poll",full)).Lease!;
        Assert.Equal("P03.K13.V33",next.Id);
        Assert.Equal(1,next.Attempt);
    }

    [Fact]
    public void ResumeKeepsVerifiedRemotePassButNeedsFreshMatchingParticipant()
    {
        var rt = new MatrixRuntime(new(Csv,Manifest),"P03.K16.V33",false,default);
        var settings = new MatrixSettings(DiscoverySeconds:150, Strict:true, RequireRemote:true);
        var coordinator = new MatrixCoordinator(root.FullName,rt,settings,true,clock:clock);
        var full = Advertise(rt) with {Layers=["L3","L4"]};
        var server = coordinator.Exchange("remote",new("poll",full)).Lease!;
        coordinator.Exchange("remote",new("start",Lease:server));
        coordinator.Exchange("remote",new("finish",Lease:server,Result:Return(rt,server)));
        var client = coordinator.Exchange("local",new("poll",full)).Lease!;
        coordinator.Exchange("local",new("start",Lease:client));
        var paused = coordinator.Tick(_=>null,"PAUSED")!;
        var stable = Assert.Single(paused.Rows,r=>r.Status=="PASS");
        Assert.Equal("CANCELLED",paused.Rows.Single(r=>r.Id==client.Id).Status);
        clock.Advance(180);
        var resumed = new MatrixCoordinator(root.FullName,rt,settings,true,paused.Batch,clock:clock);
        var available = full with {Layers=["L3"],Capabilities=new() { [server.Id]=server.Runtime }};
        Assert.Equal("wait",resumed.Exchange("local",new("poll",full)).Action);
        Assert.Equal("wait",resumed.Exchange("other",new("poll",available)).Action);
        Assert.Equal("wait",resumed.Exchange("local",new("poll",full)).Action);
        var wrong = available with {Capabilities=new() { [server.Id]=server.Runtime with {Fingerprint=new('b',64)} }};
        Assert.Equal("wait",resumed.Exchange("remote",new("poll",wrong)).Action);
        Assert.Equal("wait",resumed.Exchange("local",new("poll",full)).Action);
        Assert.Equal("wait",resumed.Exchange("remote",new("poll",available)).Action);
        var retried = resumed.Exchange("local",new("poll",full)).Lease!;
        Assert.Equal(client.Id,retried.Id);
        Assert.NotEqual(client.Challenge,retried.Challenge);
        Assert.Equal(2,retried.Attempt);
        Assert.Equal("stop",resumed.Exchange("local",new("start",Lease:client)).Action);
        resumed.Tick(_=>null,"PAUSED");
        var verified = MatrixResult.Read(root.FullName,paused.Batch,true);
        Assert.Equal(stable,Assert.Single(verified.Rows,r=>r.Status=="PASS"));
    }

    [Fact]
    public void OnlineWorkerWithNoCapacityHitsResourceTimeoutAndNotRemoteLost()
    {
        var rt = Runtime("P03,V33");
        var coordinator = new MatrixCoordinator(root.FullName,rt,
            new(DiscoverySeconds:5,IdleSeconds:75,Strict:true,RequireRemote:true),true,clock:clock);
        var remote = Start(coordinator,rt,"remote");
        coordinator.Exchange("remote",new("finish",Lease:remote,Result:Return(rt,remote)));
        var busy = Advertise(rt) with { Layers=[], Capabilities=[] };
        clock.Advance(50);
        Assert.Equal("wait",coordinator.Exchange("remote",new("poll",busy)).Action);
        clock.Advance(30);
        var blocked = coordinator.Tick(_=>null)!;
        Assert.Null(coordinator.PauseReason);
        Assert.Equal("BLOCKED",blocked.Status);
        Assert.Equal("RESOURCE_LIMIT",blocked.Rows.Single(r=>r.Status=="BLOCKED").Category);
    }

    [Fact]
    public void OtherNodesAndMismatchedPollsDoNotExtendTheLastValidRemoteContact()
    {
        var rt = Runtime("P03,V33");
        var coordinator = new MatrixCoordinator(root.FullName,rt,
            new(Strict:true,RequireRemote:true),true,clock:clock);
        var lease = Start(coordinator,rt,"remote");
        coordinator.Exchange("remote",new("finish",Lease:lease,Result:Return(rt,lease)));
        var busy = Advertise(rt) with { Layers=[],Capabilities=[] };
        clock.Advance(59);
        coordinator.Exchange("remote",new("poll",busy));
        clock.Advance(59);
        coordinator.Exchange("other",new("poll",busy));
        coordinator.Exchange("remote",new("poll",busy with {PlanHash="unrelated"}));
        Assert.Null(coordinator.Tick(_=>null));
        clock.Advance(1);
        Assert.Equal("stop",coordinator.Exchange("local",new("poll",Advertise(rt))).Action);
        Assert.Null(coordinator.NodeStatus("remote"));
        Assert.Equal("PAUSED",coordinator.Tick(_=>null)!.Status);
        Assert.Contains("REMOTE_LOST",coordinator.PauseReason);
    }

    [Fact]
    public void StrictModePausesOnBrokenDriverButNotAnObservedProductFailure()
    {
        var rt = Runtime("V33,P03");
        var coordinator = new MatrixCoordinator(root.FullName, rt, new(Retries:0, Strict:true), true, clock:clock);
        var first = Start(coordinator,rt);
        coordinator.Exchange(first.Node,new("finish",Lease:first,Result:new("FAIL","Old upload submitted chat")));
        Assert.Null(coordinator.PauseReason);
        var second = Start(coordinator,rt);
        coordinator.Exchange(second.Node,new("finish",Lease:second,Result:new("FAIL","退出",Diagnostic:"NameError: missing")));
        Assert.Equal("stop",coordinator.Exchange(first.Node,new("poll",Advertise(rt))).Action);
        var result = coordinator.Tick(_=>null)!;
        Assert.Equal("PAUSED",result.Status);
        Assert.Equal("PRODUCT_FAILURE",result.Rows.Single(r=>r.Id==first.Id).Category);
        var broken = result.Rows.Single(r=>r.Id==second.Id);
        Assert.Equal("DRIVER_FAILURE",broken.Category);
        Assert.Contains("NameError",File.ReadAllText(Path.Combine(Path.GetDirectoryName(result.ReportPath)!,broken.Diagnostic!)));
        Assert.Equal("PAUSED",MatrixResult.Read(root.FullName,result.Batch,true).Status);
    }

    [Fact]
    public void RepeatedRootTripsCircuitAndFencesOtherLeases()
    {
        var rt = Runtime("V33,P03,V33A");
        var coordinator = new MatrixCoordinator(root.FullName,rt,new(Retries:0,CircuitLimit:2),true,clock:clock);
        var active = Start(coordinator,rt,"third");
        foreach (string name in new[] {"first","second"})
        {
            var lease = Start(coordinator,rt,name);
            coordinator.Exchange(name,new("finish",Lease:lease,Result:new("FAIL","fmlcore not found "+lease.Challenge)));
        }
        var result=coordinator.Tick(_=>null)!;
        Assert.Equal("PAUSED",result.Status);
        Assert.Equal(2,result.Rows.Count(r=>r.Cause=="library"));
        Assert.Equal("CANCELLED",result.Rows.Single(r=>r.Id==active.Id).Status);
        Assert.DoesNotContain(result.Rows,r=>r.Status=="RUNNING");
        Assert.Equal("stop",coordinator.Exchange("third",new("heartbeat",Lease:active)).Action);
    }

    [Fact]
    public void ExpiredLeaseIsReassignedAndNeitherLateNorCrossNodeResultsCanWin()
    {
        var rt = Runtime();
        var coordinator = Create(rt);
        var poll = Advertise(rt);
        Assert.Equal("wait", coordinator.Exchange("first", new("poll", poll with { ManifestHash = "wrong" })).Action);
        var first = Start(coordinator, rt);
        Assert.Equal("wait", coordinator.Exchange("other", new("poll", poll)).Action);
        clock.Advance(59);
        Assert.Equal("continue", coordinator.Exchange("first", new("heartbeat", Lease: first)).Action);
        clock.Advance(58);
        Assert.Equal("stop", coordinator.Exchange("other", new("heartbeat", Lease: first)).Action);
        clock.Advance(3);
        Assert.Null(coordinator.Tick(_ => null));
        clock.Advance(3);
        var second = Start(coordinator, rt, "other");
        Assert.NotEqual(first.Challenge, second.Challenge);
        Assert.Equal(2, second.Attempt);
        Assert.Equal("stop", coordinator.Exchange("first", new("finish", Lease: first, Result: Return(rt, first))).Action);
        Assert.Equal("stop", coordinator.Exchange("first", new("finish", Lease: second, Result: Return(rt, second))).Action);
        var request = new MatrixRequest("finish", Lease: second, Result: Return(rt, second));
        Assert.Equal("ack", coordinator.Exchange("other", request).Action);
        Assert.Equal("stop", coordinator.Exchange("other", request).Action);
        var result = coordinator.Tick(_ => null)!;
        Assert.Equal("PASS", Assert.Single(result.Rows).Status);
        Assert.Equal("FAIL", result.Status);
        Assert.Equal(1, result.Unstable);
        Assert.Equal(1, result.ExitCode);
        var checkpoint = MatrixCheckpoint.Read(root.FullName, result.Batch);
        Assert.Empty(checkpoint.VerifiedStable);
        Assert.Equal(first.Id, Assert.Single(checkpoint.Remaining(true)!.Items));
        Assert.Equal(result.Rows, Create(rt, "auto").Tick(_ => null)!.Rows);
    }

    [Fact]
    public void CrashRecoveryFencesRemoteWorkTrimsTornAppendAndRefusesChangedEvidence()
    {
        var rt = Runtime();
        var coordinator = Create(rt);
        var lease = Start(coordinator, rt);
        string folder = MatrixJournal.Folder(root.FullName, lease.Batch);
        File.AppendAllText(Path.Combine(folder, "results.jsonl"), "{\"torn\":");
        var resumed = Create(rt, lease.Batch);
        Assert.Equal("wait", resumed.Exchange("other", new("poll", Advertise(rt))).Action);
        Assert.Equal("ack", resumed.Exchange("first", new("finish", Lease: lease, Result: Return(rt, lease))).Action);
        var result = resumed.Tick(_ => null)!;
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(1, Assert.Single(MatrixResult.Read(root.FullName, lease.Batch, verify: true).Rows).Attempts);
        Assert.Throws<InvalidDataException>(() => Create(Runtime("P03"), lease.Batch));
        File.AppendAllText(Path.Combine(folder, result.Rows[0].Evidence!), "changed");
        Assert.Throws<InvalidDataException>(() => MatrixResult.Read(root.FullName, lease.Batch, verify: true));
        Assert.Throws<InvalidDataException>(() => Create(rt, lease.Batch));
        Assert.Throws<ArgumentException>(() => MatrixResult.Read(root.FullName, ".."));
    }

    [Fact]
    public void CheckpointVerifiesCommittedRowsAfterSnapshotAndKeepsOriginalBatchUntouched()
    {
        var runtime = Runtime("P03,V33,V33A");
        var coordinator = Create(runtime);
        var done = Start(coordinator, runtime);
        coordinator.Exchange(done.Node, new("finish", Lease: done, Result: Return(runtime, done)));
        var interrupted = Start(coordinator, runtime);
        Assert.Null(coordinator.Tick(_ => null));
        var dir = MatrixJournal.Folder(root.FullName, done.Batch);
        var summary = Path.Combine(dir, "summary.json");
        var events = Path.Combine(dir, "results.jsonl");
        var before = File.ReadAllBytes(summary);
        coordinator.Tick(_ => null, "CANCELLED");
        File.WriteAllBytes(summary, before); // simulate a crash between the append and the replacement
        var committed = File.ReadAllBytes(events);
        var checkpoint = MatrixCheckpoint.FromSummary(summary);
        Assert.Equal("RUNNING", checkpoint.SnapshotStatus);
        Assert.Equal(done.Id, Assert.Single(checkpoint.VerifiedStable));
        Assert.Equal("CANCELLED", checkpoint.Rows.Single(r => r.Id == interrupted.Id).Status);
        Assert.Single(checkpoint.Rows, r => r.Status == "NOT_RUN");
        var plan = checkpoint.Remaining(false)!;
        Assert.Null(plan.ReuseBatch);
        Assert.Equal(2, plan.Items.Length);
        Assert.DoesNotContain(done.Id, plan.Items);
        Assert.Null(checkpoint.Remaining(true));
        Assert.Equal(before, File.ReadAllBytes(summary));
        Assert.Equal(committed, File.ReadAllBytes(events));
        Assert.Throws<InvalidDataException>(() => MatrixResult.Read(root.FullName, done.Batch, true));

        var proof = checkpoint.Rows.Single(r => r.Id == done.Id).Evidence!;
        File.AppendAllText(Path.Combine(dir, proof), "edited");
        var bad = MatrixCheckpoint.FromSummary(summary);
        Assert.Equal("UNVERIFIED", bad.Rows.Single(r => r.Id == done.Id).Status);
        Assert.Empty(bad.VerifiedStable);
        Assert.Contains(done.Id, bad.Remaining(false)!.Items);
        Assert.Equal(done.Id, Assert.Single(bad.Remaining(true)!.Items));
        File.AppendAllText(events, "{\"torn\":");
        Assert.Throws<InvalidDataException>(() => MatrixCheckpoint.FromSummary(summary));
        Assert.EndsWith("{\"torn\":", File.ReadAllText(events));
    }

    [Fact]
    public void CheckpointRejectsInconsistentSnapshotsFrozenItemsAndCrossAttemptResults()
    {
        var runtime = Runtime("P03,V33");
        var coordinator = Create(runtime);
        var lease = Start(coordinator, runtime);
        coordinator.Exchange(lease.Node, new("finish", Lease: lease, Result: Return(runtime, lease)));
        coordinator.Tick(_ => null);
        var dir = MatrixJournal.Folder(root.FullName, lease.Batch);
        var events = Path.Combine(dir, "results.jsonl");
        var summary = Path.Combine(dir, "summary.json");
        var snapshot = MatrixResult.Read(root.FullName, lease.Batch);
        var changed = snapshot with { Rows = snapshot.Rows.Select(r => r with { Detail = "bad" }).ToArray() };
        File.WriteAllBytes(summary, JsonSerializer.SerializeToUtf8Bytes(changed, CompatPlan.Json));
        Assert.Throws<InvalidDataException>(() => MatrixCheckpoint.FromSummary(summary));
        File.WriteAllBytes(summary, JsonSerializer.SerializeToUtf8Bytes(snapshot, CompatPlan.Json));
        var original = File.ReadAllText(events);
        File.WriteAllText(events, original.Replace(lease.Batch, Guid.NewGuid().ToString("N")));
        Assert.Throws<InvalidDataException>(() => MatrixCheckpoint.FromSummary(summary));
        File.WriteAllText(events, original);
        var plan = Path.Combine(dir, "plan.json");
        var hash = runtime.Items[lease.Id].JarHashes[0];
        File.WriteAllText(plan, File.ReadAllText(plan).Replace(hash, new string('0', 64)));
        Assert.Throws<InvalidDataException>(() => MatrixCheckpoint.FromSummary(summary));
    }

    [Fact]
    public void LocalInterruptionResumesWithoutChargingAnUnfinishedJobAsACompletedFailure()
    {
        var rt = Runtime();
        var coordinator = Create(rt, retries: 0);
        var original = Start(coordinator, rt, "local");
        var resumed = Create(rt, "auto", 0);
        var fresh = Start(resumed, rt);
        Assert.Equal(original.Batch, fresh.Batch);
        Assert.Equal(2, fresh.Attempt);
        Assert.Equal("stop", resumed.Exchange("local", new("finish", Lease: original, Result: Return(rt, original))).Action);
        resumed.Exchange("first", new("finish", Lease: fresh, Result: Return(rt, fresh)));
        Assert.Equal("PASS", resumed.Tick(_ => null)!.Status);
        Assert.Equal(0, MatrixResult.Read(root.FullName, fresh.Batch, verify: true).Unstable);
    }

    [Fact]
    public void CancellationFencesOldLeasesAndLeavesUndispatchedItemsResumable()
    {
        var rt = Runtime("P03,V33");
        var coordinator = Create(rt);
        var lease = Start(coordinator, rt);
        var result = coordinator.Tick(_ => null, "CANCELLED")!;
        Assert.Equal(130, result.ExitCode);
        Assert.Equal(1, result.Counts["NOT_RUN"]);
        Assert.Equal(1, result.Counts["CANCELLED"]);
        Assert.Equal("stop", coordinator.Exchange("first", new("heartbeat", Lease: lease)).Action);
        Assert.Equal("stop", coordinator.Exchange("first", new("finish", Lease: lease, Result: Return(rt, lease))).Action);
        Assert.False(coordinator.AwaitingCleanup);
        var resumed = Create(rt, lease.Batch);
        Assert.Equal(lease.Id, Start(resumed, rt).Id);
        Assert.NotEqual(lease.Id, Start(resumed, rt, "other").Id);
    }

    [Fact]
    public void HardTimeoutAndMissingCapabilitiesAreBoundedEvenWithoutAWorker()
    {
        var rt = Runtime("P03,V33");
        var coordinator = Create(rt, retries: 0, timeout: 10);
        var first = Start(coordinator, rt);
        clock.Advance(11);
        Assert.Equal("stop", coordinator.Exchange("first", new("heartbeat", Lease: first)).Action);
        Assert.True(coordinator.AwaitingCleanup);
        Assert.Equal("stop", coordinator.Exchange("first", new("finish", Lease: first, Result: Return(rt, first))).Action);
        Assert.False(coordinator.AwaitingCleanup);
        clock.Advance(5);
        var result = coordinator.Tick(_ => "无合适节点")!;
        Assert.Equal(1, result.Counts["TIMEOUT"]);
        Assert.Equal(1, result.Counts["BLOCKED"]);
        Assert.Equal("FAIL", result.Status);
        Assert.NotNull(result.Rows[0].Detail);
    }

    [Fact]
    public void PartialReceiptCannotBePromotedOrSilentlyDiscardedOnResume()
    {
        var rt = Runtime();
        var coordinator = Create(rt);
        var lease = Start(coordinator, rt);
        var receipt = Return(rt, lease, "PARTIAL");
        coordinator.Exchange("first", new("finish", Lease: lease, Result: receipt));
        clock.Advance(6);
        var result = coordinator.Tick(_ => "离线")!;
        Assert.Equal("PARTIAL", result.Status);
        Assert.Equal(result.Rows, Create(rt, result.Batch).Tick(_ => null)!.Rows);
        var next = Create(rt, retries: 0);
        var other = Start(next, rt);
        next.Exchange("first", new("finish", Lease: other, Result: receipt with { Status = "PASS" }));
        Assert.Equal("FAIL", next.Tick(_ => null)!.Status);
    }

    [Fact]
    public async Task TwoPairedWorkersGetDistinctJobsAndControllerReplaysBothOverHttps()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var rt = Runtime("P03,V33");
        await using var host = new RunnerHost(root.FullName, false, deferController: true);
        await host.ListenAsync("https://127.0.0.1:0");
        await using var a = new NodeClient(Path.Combine(root.FullName, "a"));
        await using var b = new NodeClient(Path.Combine(root.FullName, "b"));
        await a.PairAsync(host.Address, host.Fingerprint, host.CreatePairingCode(), "a", stop.Token);
        await b.PairAsync(host.Address, host.Fingerprint, host.CreatePairingCode(), "b", stop.Token);
        var finished = host.RunMatrixAsync(rt, new(2, 0, 10), null, false, stop.Token);
        async Task<MatrixReply> Send(NodeClient client, MatrixRequest message) =>
            Protocol.Decode<MatrixReply>(await client.ExchangeAsync(MatrixRequest.Prefix + Protocol.Encode(message), stop.Token));
        var offers = await Task.WhenAll(new[] { a, b }.Select(client => Send(client, new("poll", Advertise(rt)))));
        var first = offers[0].Lease!;
        var second = offers[1].Lease!;
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal("stop", (await Send(b, new("start", Lease: first))).Action);
        foreach (var (worker, lease) in new[] { (a, first), (b, second) })
        {
            Assert.Equal(worker.DeviceId, lease.Node);
            Assert.Equal("continue", (await Send(worker, new("start", Lease: lease))).Action);
            Assert.Equal("ack", (await Send(worker, new("finish", Lease: lease, Result: Return(rt, lease)))).Action);
        }
        var result = await finished;
        Assert.Equal("PASS", result.Status);
        Assert.Equal(2, result.PeakParallel);
        Assert.Equal(2, result.Counts["PASS"]);
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "instances")));
    }

    [Fact]
    public async Task MatrixTaskReportsAllMissingBranchesAndStillRunsTheNextTask()
    {
        var path = Path.Combine(root.FullName, "suite.json");
        File.WriteAllText(path, """
            {"version":1,"name":"compat","tasks":[
              {"id":"complete","kind":"matrix","ids":["P03"]},
              {"id":"packages","kind":"inspect"}]}
            """);
        var suite = SuiteRun.Load(path, new(Csv: Csv, Manifest: Manifest), default);
        await using var host = new RunnerHost(root.FullName, deferController: true);
        var result = await suite.RunAsync(host, default);
        Assert.Equal("BLOCKED", result.Status);
        Assert.Equal(7, result.Counts["BLOCKED"]);
        Assert.Equal("PASS", result.Tasks.Last().Status);
        Assert.True(File.Exists(result.Tasks.First().ReportPath));
        Assert.All(result.Tasks.First().Items, row => Assert.Equal(0, row.Attempts));
    }
}
