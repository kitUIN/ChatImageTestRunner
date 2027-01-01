using System.Text.Json;
using Runner.Controller;
using Runner.Core;
using Runner.Minecraft;
using Runner.Reporting;
using Runner.Services;
using Runner.Storage;

namespace Runner.Tests;

public sealed class BatchTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("RunnerBatchTests-");
    private JobStore? store;
    private BootQueue queue;
    private static readonly Capacity Full = new(true, true, true, 8192, 8192, ForgeRuntime.LockSha256,
        1024, true, true, true, ServerRuntime.LockSha256, 2, 1);
    private static readonly Capacity Headless = Full with { AllowBoot = false, AllowNetwork = false,
        Graphics = false, GraphicsSlots = 0, FreeMb = 2048, DiskMb = 2048 };

    public BatchTests() => queue = Open();

    private BootQueue Open()
    {
        store?.Dispose();
        store = new JobStore(root.FullName);
        return new BootQueue(root.FullName, store);
    }

    private static BootPlan Plan(Job job)
    {
        string? session = job.View.Cases == "boot" ? null : job.View.Cases;
        var plan = new BootPlan(session == null ? Protocol.Target : Protocol.SessionTarget, ForgeRuntime.LockSha256,
            new("887374d6653d12ab9a461a8bd3bc8e54881bc8f09f7772da96d75c0737664cfd", 1335362),
            new("428c5468522221842951f27c604b73f9ee94d24e4e586d55bdb2fcb7b9727278", 62460),
            "d6b0a0d014bfb5f209ae4b26384c10b392f525e1c88637e97c9196ba0a2c6f38",
            session, job.View.BatchId, session?[0] is 'S' or 'N' or 'R' ? ServerRuntime.LockSha256 : null);
        plan.Validate(ForgeRuntime.LockSha256);
        return plan;
    }

    private void Prepare(Job job, BootPlan? plan = null) =>
        queue.Ready(job.View.Id, new(plan ?? Plan(job), new Dictionary<string, string>()));

    private Job[] Submit(params string[] cases)
    {
        var jobs = queue.EnqueueBatch(root.FullName, Reports.Plan("full", cases), buildFromSource: true);
        foreach (var job in jobs) Prepare(job);
        return jobs;
    }

    private Reply Poll(string node, Capacity capacity) => queue.Exchange(node, new Request("poll", capacity));

    private Assignment Start(string node, Capacity capacity)
    {
        var offer = Poll(node, capacity);
        Assert.Equal("offer", offer.Action);
        var task = Assert.IsType<Assignment>(offer.Task);
        task.Validate(node, capacity.RuntimeSha256);
        Assert.Equal("continue", queue.Exchange(node, new Request("start", Task: task)).Action);
        return task;
    }

    private static JsonElement Report(BatchState batch) =>
        JsonElement.Parse(File.ReadAllBytes(Path.ChangeExtension(batch.ReportPath, ".json")));

    [Theory]
    [InlineData("fast", 1)]
    [InlineData("full", 26)]
    [InlineData("release", 30)]
    public void AtomicBatchOrderAndSourceChoiceSurviveAControllerRestart(string mode, int sessions)
    {
        var plan = Reports.Plan(mode, []);
        var rows = queue.EnqueueBatch(root.FullName, plan, true);
        Assert.Equal(sessions, rows.Length);
        var original = Assert.Single(queue.Batches);
        Assert.False(original.Finished);
        Assert.All(rows, job => Assert.Equal(original.Id, job.View.BatchId));
        Assert.Equal(plan.Sessions.Select(session => string.Join(',', session.Cases)), rows.Select(job => job.View.Cases));
        queue = Open();
        Assert.Equal(original, Assert.Single(queue.Batches));
        Assert.Equal(rows, queue.Pending);
        Assert.All(queue.Pending, job => Assert.True(job.BuildFromSource));
        Assert.Equal("wait", Poll("node", Full).Action);
    }

    [Fact]
    public void BatchCannotSilentlySwitchToAnUnscopedBootOrAnotherSession()
    {
        var job = Assert.Single(queue.EnqueueBatch(root.FullName, Reports.Plan("full", ["S02"]), false));
        var plan = Plan(job);
        Assert.Throws<InvalidDataException>(() => Prepare(job, plan with { BatchId = null }));
        Assert.Throws<InvalidDataException>(() => Prepare(job, plan with { BatchId = Guid.NewGuid().ToString("N") }));
        Assert.Throws<InvalidDataException>(() => Prepare(job, plan with { Session = "S01" }));
        Assert.Throws<InvalidDataException>(() => Prepare(job,
            plan with { Target = Protocol.Target, BatchId = null, Session = null, ServerLock = null }));
        Assert.Null(Assert.Single(queue.Pending).Plan);
    }

    [Theory]
    [InlineData("release")]
    [InlineData("driver")]
    [InlineData("core")]
    [InlineData("runtime")]
    public void RestoredBatchCannotMixDifferentBuilds(string change)
    {
        var jobs = queue.EnqueueBatch(root.FullName, Reports.Plan("full", ["boot", "S02"]), true);
        Prepare(jobs[0]);
        queue = Open();
        var plan = Plan(jobs[1]);
        string other = Protocol.Hash("drift"u8);
        Prepare(jobs[1], change switch
        {
            "release" => plan with { Release = plan.Release with { Sha256 = other } },
            "driver" => plan with { Driver = plan.Driver with { Sha256 = other } },
            "core" => plan with { CoreSha256 = other },
            "runtime" => plan with { RuntimeSha256 = other },
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        });
        Assert.Equal("BLOCKED", queue.History.Single(j => j.Id == jobs[1].View.Id).Status);
        Assert.Equal(jobs[0].View.Id, Assert.Single(queue.Pending).View.Id);
    }

    [Fact]
    public void PausedOrIneligibleServerDoesNotBlockALaterSinglePlayerSession()
    {
        var first = Assert.Single(Submit("S02"));
        var second = Assert.Single(Submit("world", "chat"));
        var paused = Full with { AllowBoot = false, AllowServer = false, AllowNetwork = false };
        Assert.Equal("wait", Poll("paused", paused).Action);
        Assert.All(queue.Pending, job => Assert.Null(job.Owner));
        var client = Start("client", Full with { Eula = false, ServerSlots = 0 });
        Assert.Equal(second.View.Id, client.JobId);
        Assert.Equal("world,chat", client.Plan.Session);
        var remaining = queue.Pending.Single(j => j.View.Id == first.View.Id);
        Assert.Contains("EULA", remaining.View.Step);
        Assert.Null(remaining.Owner);
        Assert.Equal(first.View.Id, Start("headless", Headless).JobId);
    }

    [Fact]
    public void ServerAdmissionRequiresLocalConsentAndChecksSpaceLockAndSlotsBeforeAssignment()
    {
        var job = Assert.Single(Submit("S01"));
        var gaps = new (Capacity Node, string Reason)[]
        {
            (Headless with { Eula = false }, "EULA"),
            (Headless with { DiskMb = 2047 }, "磁盘"),
            (Headless with { RequiredDiskMb = 2049 }, "磁盘"),
            (Headless with { ServerSlots = 0 }, "槽"),
            (Headless with { AllowServer = false }, "未允许"),
            (Headless with { FreeMb = 2047 }, "内存"),
            (Headless with { ServerLock = null }, "依赖锁")
        };
        foreach (var (node, reason) in gaps)
        {
            var reply = Poll("node", node);
            Assert.Equal("wait", reply.Action);
            Assert.Contains(reason, reply.Reason);
            var pending = Assert.Single(queue.Pending);
            Assert.Equal(reply.Reason, pending.View.Step);
            Assert.Equal(0, pending.Attempt);
            Assert.Null(pending.Owner);
        }
        Assert.Equal(job.View.Id, Start("node", Headless).JobId);
    }

    [Theory]
    [InlineData("N06", "N01,N02,N03,N04,N05,N06")]
    [InlineData("R01", "R01")]
    public void VerifiedRestartReleasesOneCompleteNetworkSessionOnlyToACapableNode(string selected, string group)
    {
        var jobs = Submit(selected);
        var server = Start("dedicated", Headless);
        Assert.Equal("S01,S02", server.Plan.Session);
        Assert.Equal("wait", Poll("other", Full).Action);
        Assert.Contains("S02", queue.Pending.Single(j => j.View.Id == jobs[1].View.Id).View.Step);
        var receipt = ReplayServer(server, includeRestart: true);
        Assert.Equal("PASS", receipt.Reason);
        var completed = queue.Snapshot.Single(j => j.View.Id == server.JobId);
        Assert.Equal(ArchivedRun, SessionManifest.Replay(completed).Task.RunId);
        Assert.Throws<InvalidOperationException>(() => queue.Retry(server.JobId));
        foreach (var gap in new[]
        {
            Full with { GraphicsSlots = 1 }, Full with { ServerSlots = 0 }, Full with { AllowNetwork = false },
            Full with { FreeMb = 5631 }, Full with { DiskMb = 4095 }, Full with { Eula = false }
        })
        {
            Assert.Equal("wait", Poll("other", gap).Action);
            Assert.Null(Assert.Single(queue.Pending).Owner);
        }
        var network = Start("other", Full with { AllowServer = false, FreeMb = 5632, DiskMb = 4096 });
        Assert.Equal(group, network.Plan.Session);
        Assert.Equal(server.Plan.BatchId, network.Plan.BatchId);
        Assert.Equal(server.Plan.Release, network.Plan.Release);
        Assert.Equal("wait", Poll("third", Full).Action);
    }

    [Fact]
    public void MissingRestartBlocksOnlyDependentSessionsAndIsCountedOnce()
    {
        Submit("N01", "R01");
        var server = Start("dedicated", Headless);
        Assert.Equal("FAIL", ReplayServer(server, includeRestart: false).Reason);
        Assert.Equal("wait", Poll("other", Full).Action);
        Assert.Empty(queue.Pending);
        var batch = Assert.Single(queue.Batches);
        Assert.Equal("FAIL", batch.Status);
        var report = Report(batch);
        Assert.Equal(1, report.GetProperty("exit_code").GetInt32());
        var rows = report.GetProperty("cases").EnumerateArray().ToDictionary(r => r.GetProperty("case").GetString()!,
            r => r.GetProperty("status").GetString());
        Assert.Equal("PASS", rows["S01"]);
        Assert.Equal("FAIL", rows["S02"]);
        Assert.Equal("BLOCKED", rows["N01"]);
        Assert.Equal("BLOCKED", rows["R01"]);
        queue = Open();
        Assert.Equal(batch, Assert.Single(queue.Batches));
        Assert.Equal(4, Report(batch).GetProperty("attempts").GetInt32());
    }

    [Fact]
    public void CompletedBatchPersistsAndArchiveVerificationCatchesEvidenceEdits()
    {
        Submit("S02");
        var server = Start("dedicated", Headless);
        Assert.Equal("PASS", ReplayServer(server, includeRestart: true).Reason);
        var batch = Assert.Single(queue.Batches);
        Assert.True(batch.Finished);
        Assert.Equal("PASS", batch.Status);
        Assert.Equal(0, Report(batch).GetProperty("exit_code").GetInt32());
        queue = Open();
        Assert.Equal(batch, Assert.Single(queue.Batches));
        var job = Assert.Single(JobStore.Read(root.FullName));
        Assert.Equal(ArchivedRun, SessionManifest.Replay(job).Task.RunId);
        Assert.Equal(2, SessionManifest.ReplayBatch([job], batch.Id));
        Assert.Throws<InvalidDataException>(() =>
            SessionManifest.ReplayBatch([job with { BatchCases = "boot,S01,S02" }], batch.Id));
        File.AppendAllText(Path.Combine(job.View.EvidencePath, "proof", "server-S02.json"), "\n");
        Assert.Throws<InvalidDataException>(() => SessionManifest.Replay(job));
    }

    [Fact]
    public void SuccessfulRestartCannotUnlockNetworkJobsInAnotherBatch()
    {
        Submit("S02");
        var active = Start("dedicated", Headless);
        var second = Submit("N01");
        Assert.Equal("PASS", ReplayServer(active, includeRestart: true).Reason);
        var networkOnly = Full with { AllowBoot = false, AllowServer = false };
        Assert.Equal("wait", Poll("other", networkOnly).Action);
        Assert.All(queue.Pending, j => Assert.Null(j.Owner));
        Assert.Contains("S02", queue.Pending.Single(j => j.View.Id == second[1].View.Id).View.Step);
    }

    [Fact]
    public void RetryAfterTimeoutRetainsTheFailureAndMarksThePassingReplayUnstable()
    {
        var job = Assert.Single(Submit("S02"));
        var first = Start("node", Headless);
        var failure = BootResult.Create(first, -1, "", [], "timeout");
        var request = new Request("finish", Task: first, Result: failure);
        Assert.Equal("FAIL", queue.Exchange("node", request).Reason);
        Prepare(queue.Retry(job.View.Id));
        Assert.False(Assert.Single(queue.Batches).Finished);
        Assert.Equal("stop", queue.Exchange("node", request).Action);
        var second = Start("other", Headless);
        Assert.Equal(2, second.Attempt);
        Assert.NotEqual(first.RunId, second.RunId);
        Assert.Equal("PASS", ReplayServer(second, includeRestart: true).Reason);
        var final = Assert.Single(queue.Batches);
        Assert.Equal("FAIL", final.Status);
        var report = Report(final);
        Assert.Equal(1, report.GetProperty("exit_code").GetInt32());
        Assert.Empty(report.GetProperty("errors").EnumerateArray());
        Assert.Equal(new[] { "S01", "S02" }, report.GetProperty("unstable").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(4, report.GetProperty("attempts").GetInt32());
    }

    [Fact]
    public void RetryThatFailsBeforeClaimGetsANewAttemptNumber()
    {
        var id = Assert.Single(Submit("boot")).View.Id;
        queue.Block(id, "preparation failed");
        queue.Retry(id);
        queue.Cancel(id);
        var records = Assert.Single(queue.Snapshot).Outcomes!;
        Assert.Equal(new[] { 1, 2 }, records.Select(row => row.Attempt));
        var report = Report(Assert.Single(queue.Batches));
        Assert.Empty(report.GetProperty("errors").EnumerateArray());
    }

    [Fact]
    public async Task DesktopAndReadOnlyCliSeeTheSamePersistedBatchStateAndCancellation()
    {
        var first = Submit("N01", "R01");
        var second = Assert.Single(Submit("boot"));
        queue.Block(second.View.Id, "no space");
        store!.Dispose();
        store = null;
        await using var host = new RunnerHost(root.FullName, localEnabled: false, deferController: true);
        Assert.Equal(JobStore.Read(root.FullName).Select(row => row.View), host.Jobs);
        Assert.Equal(2, host.Batches.Count);
        var id = first[0].View.BatchId;
        Assert.False(host.Batches.Single(b => b.Id == id).Finished);
        host.CancelBatch(id);
        var finished = host.Batches.Single(b => b.Id == id);
        Assert.Equal("CANCELLED", finished.Status);
        Assert.True(finished.Finished);
        Assert.True(File.Exists(finished.ReportPath));
        Assert.Equal("BLOCKED", host.Batches.Single(b => b.Id == second.View.BatchId).Status);
        Assert.Equal(JobStore.Read(root.FullName).Select(row => row.View), host.Jobs);
        Assert.All(host.Jobs.Where(row => row.BatchId == id), row => Assert.Equal("CANCELLED", row.Status));
    }

    // Restore an in-flight assignment with the archived run ID. The captured logs and
    // observations retain their original IDs and digests. Only the real review path
    // may mark either case as passed.
    private Reply ReplayServer(Assignment offered, bool includeRestart)
    {
        var task = offered with { RunId = ArchivedRun };
        var running = queue.Snapshot.Single(j => j.View.Id == offered.JobId);
        store!.Write(running with { Owner = task });
        queue = Open();
        foreach (var job in queue.Pending) Prepare(job, job.Plan!);
        Assert.Equal(task, queue.Pending.Single(j => j.View.Id == offered.JobId).Owner);
        Assert.Equal("continue", queue.Exchange(task.Node, new("heartbeat", Task: task)).Action);
        string dir = root.CreateSubdirectory(ArchivedRun).FullName;
        string proof = Directory.CreateDirectory(Path.Combine(dir, "proof")).FullName;
        File.WriteAllText(Path.Combine(proof, "server-S01.json"), FirstBoot);
        if (includeRestart) File.WriteAllText(Path.Combine(proof, "server-S02.json"), Restart);
        var bundle = ProofBundle.Pack(dir, task, 0, CancellationToken.None);
        string upload = Assert.IsType<string>(queue.UploadPath(task.Node, task.JobId, task.RunId, bundle.Sha256, bundle.Size));
        Directory.CreateDirectory(Path.GetDirectoryName(upload)!);
        File.Copy(ProofBundle.Package(dir), upload);
        var result = BootResult.Create(task, 0, "", []) with { Bundle = bundle };
        var request = new Request("finish", Task: task, Result: result);
        var reply = queue.Exchange(task.Node, request);
        Assert.Equal("ack", reply.Action);
        Assert.Equal(reply, queue.Exchange(task.Node, request));
        return reply;
    }

    // Sanitised proof from the 2026-12-29 isolated Windows Forge 47.4.32 distribution run.
    private const string ArchivedRun = "20261229-174256-5862ffa5";
    private const string FirstBoot = """
        {"runId":"20261229-174256-5862ffa5","phase":"S01","world":"ci-world-afc8fce274c7","port":11778,"sha256":"887374d6653d12ab9a461a8bd3bc8e54881bc8f09f7772da96d75c0737664cfd","runtime":"cc71f5d1ff3ac60468595d3df0a8fde845ea66effddd6eb2b557d5831482812f","pid":19788,"listener":{"pid":19788,"address":"127.0.0.1","port":11778},"version":{"name":"1.20.1","protocol":763},"classes":["io.github.kituin.chatimage.ChatImage source: mods/ChatImage-release.jar","io.github.kituin.chatimage.network.ChatImagePacket source: mods/ChatImage-release.jar"],"marker":34933414,"previousLevel":null,"savedLevel":"4a226e18645bd5b85fcb05999d824aeea2067ce1da4791925f8a95c29b95b2ab","events":[{"line":3,"text":"java version 17.0.12"},{"line":19,"text":"Forge mod loading, version 47.4.32, for MC 1.20.1 with MCP 20230612.114412"},{"line":34,"text":"Starting Minecraft server on 127.0.0.1:11778"},{"line":36,"text":"**** SERVER IS RUNNING IN OFFLINE/INSECURE MODE!"},{"line":50,"text":"Preparing level \u0022ci-world-afc8fce274c7\u0022"},{"line":60,"text":"Done (4.400s)! For help, type \u0022help\u0022"},{"line":62,"text":"There are 0 of a max of 20 players online:"},{"line":63,"text":"Created new objective [ci_world]"},{"line":64,"text":"Set [ci_world] for Probe to 34933414"},{"line":65,"text":"Probe has 34933414 [ci_world]"},{"line":67,"text":"Stopping server"},{"line":69,"text":"Saving worlds"},{"line":76,"text":"ThreadedAnvilChunkStorage: All dimensions are saved"}],"chat":[],"exitCode":0,"released":true}
        """;
    private const string Restart = """
        {"runId":"20261229-174256-5862ffa5","phase":"S02","world":"ci-world-afc8fce274c7","port":11778,"sha256":"887374d6653d12ab9a461a8bd3bc8e54881bc8f09f7772da96d75c0737664cfd","runtime":"cc71f5d1ff3ac60468595d3df0a8fde845ea66effddd6eb2b557d5831482812f","pid":36520,"listener":{"pid":36520,"address":"127.0.0.1","port":11778},"version":{"name":"1.20.1","protocol":763},"classes":["io.github.kituin.chatimage.ChatImage source: mods/ChatImage-release.jar","io.github.kituin.chatimage.network.ChatImagePacket source: mods/ChatImage-release.jar"],"marker":34933414,"previousLevel":"4a226e18645bd5b85fcb05999d824aeea2067ce1da4791925f8a95c29b95b2ab","savedLevel":"3e9993b7445c6d4e25a555bc276693ba931839a3de4ee485680e8c0175178c12","events":[{"line":3,"text":"java version 17.0.12"},{"line":14,"text":"Forge mod loading, version 47.4.32, for MC 1.20.1 with MCP 20230612.114412"},{"line":28,"text":"Starting Minecraft server on 127.0.0.1:11778"},{"line":30,"text":"**** SERVER IS RUNNING IN OFFLINE/INSECURE MODE!"},{"line":34,"text":"Preparing level \u0022ci-world-afc8fce274c7\u0022"},{"line":44,"text":"Done (3.338s)! For help, type \u0022help\u0022"},{"line":46,"text":"There are 0 of a max of 20 players online:"},{"line":47,"text":"Probe has 34933414 [ci_world]"},{"line":49,"text":"Stopping server"},{"line":51,"text":"Saving worlds"},{"line":58,"text":"ThreadedAnvilChunkStorage: All dimensions are saved"}],"chat":[],"exitCode":0,"released":true}
        """;

    public void Dispose()
    {
        store?.Dispose();
        root.Delete(recursive: true);
    }
}
