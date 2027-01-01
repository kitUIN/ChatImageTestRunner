using System.Text.Json;
using Runner.Controller;
using Runner.Core;
using Runner.Storage;

namespace Runner.Tests;

public sealed class QueueTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }

    private static readonly string Fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "boot");
    private static readonly JsonElement Baseline = JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllBytes(Path.Combine(Fixture, "baseline.json")));
    private static string Field(string key) => Baseline.GetProperty(key).GetString()!;
    private static readonly BootPlan Plan = new(Protocol.Target, Protocol.Digest(Baseline.GetProperty("dependencies")),
        new(Field("sha256"), 123), new(Field("driver_sha256"), 456), Field("core_sha256"));
    private static readonly Capacity Capable = new(true, true, true, Protocol.MemoryMb, 2048, Plan.RuntimeSha256, 2048);
    private static readonly string WrongHash = new('0', 64);
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("RunnerQueue-");
    private readonly Clock _clock = new();
    private readonly PreparedBoot _prepared;
    private JobStore _store;
    private BootQueue _queue;

    public QueueTests()
    {
        _store = new JobStore(_root.FullName);
        _queue = new BootQueue(_root.FullName, _store, _clock);
        _prepared = new(Plan, new Dictionary<string, string>
        {
            [Plan.Release.Sha256] = Path.Combine(_root.FullName, "release.jar")
        });
    }

    private void Restart()
    {
        _store.Dispose();
        _store = new JobStore(_root.FullName);
        _queue = new BootQueue(_root.FullName, _store, _clock);
    }

    private string Enqueue()
    {
        var job = _queue.Enqueue(_root.FullName);
        _queue.Ready(job.View.Id, _prepared);
        return job.View.Id;
    }

    private Reply Poll(string node, Capacity? capacity = null) => _queue.Exchange(node, new("poll", capacity ?? Capable));

    private Assignment Offer(string node)
    {
        var reply = Poll(node);
        Assert.Equal("offer", reply.Action);
        Assert.NotNull(reply.Task);
        reply.Task.Validate(node, Plan.RuntimeSha256);
        return reply.Task;
    }

    private Reply Send(Assignment task, string action, BootResult? result = null) =>
        _queue.Exchange(task.Node, new(action, Task: task, Result: result));

    private Assignment Start(string node)
    {
        var task = Offer(node);
        Assert.Equal("continue", Send(task, "start").Action);
        return task;
    }

    // Replay the archived frame only in tests. Rebind its driver events to this queue's generated run ID.
    private static BootResult Replay(Assignment task)
    {
        var log = File.ReadAllText(Path.Combine(Fixture, "smoke-boot.log")).ReplaceLineEndings("\n")
            .Replace(Field("session_id"), task.RunId);
        return BootResult.Create(task, 0, log, File.ReadAllBytes(Path.Combine(Fixture, "boot.png")));
    }

    [Fact]
    public async Task PreferredAgentGetsFirstTwoSessionsBeforeTheControllerHelps()
    {
        string node = Guid.NewGuid().ToString("N");
        _queue.Prefer(node);
        for (int i = 0; i < 4; ++i) Enqueue();
        Assert.Equal("wait", Poll("local").Action);
        Assert.Equal("wait", Poll("other").Action);
        var first = Start(node);
        Assert.Equal(Capable, await _queue.PreferredReady);
        Assert.Equal("wait", Poll("local").Action);
        Assert.Equal("ack", Send(first, "finish", Replay(first)).Action);
        var second = Start(node);
        var helper = Start("local");
        Assert.NotEqual(second.JobId, helper.JobId);
        Assert.Equal("ack", Send(helper, "finish", Replay(helper)).Action);
        Assert.Equal("wait", Poll("local").Action);
        Assert.Equal("ack", Send(second, "finish", Replay(second)).Action);
        Start(node);
    }

    [Fact]
    public async Task WorkConservingControllerStartsImmediatelyAndSharesUnleasedWorkWithLateAgent()
    {
        string node = Guid.NewGuid().ToString("N");
        _queue.Prefer(node, workConserving: true);
        for (int i = 0; i < 4; ++i) Enqueue();
        Assert.Equal("wait", Poll("other").Action);
        Assert.Equal("wait", Poll("local", Capable with { Graphics = false }).Action);
        var first = Start("local");
        Assert.False(_queue.PreferredReady.IsCompleted);
        var agent = Start(node);
        Assert.Equal(Capable, await _queue.PreferredReady);
        Assert.NotEqual(first.JobId, agent.JobId);
        Assert.Equal("wait", Poll("local").Action);
        Assert.Equal("wait", Poll(node).Action);
        Assert.Equal("ack", Send(first, "finish", Replay(first)).Action);
        var next = Start("local");
        Assert.NotEqual(agent.JobId, next.JobId);
        Assert.Equal("ack", Send(agent, "finish", Replay(agent)).Action);
        Assert.Equal("wait", Poll("other").Action);
        Assert.NotEqual(next.JobId, Start(node).JobId);
    }

    [Fact]
    public void ControllerFillsCapacityGapsWithoutClaimingLeasedWork()
    {
        string node = Guid.NewGuid().ToString("N");
        _queue.Prefer(node);
        Enqueue();
        Assert.Equal("wait", Poll(node, Capable with { Graphics = false }).Action);
        Start("local");
        Assert.Equal("wait", Poll(node).Action);
    }

    [Fact]
    public void QueuedWorkWaitsForAnAuthorizedCapableWorker()
    {
        var job = _queue.Enqueue(_root.FullName);
        Assert.Equal("wait", Poll("local").Action);
        _queue.Ready(job.View.Id, _prepared);
        _queue.Tick(localEnabled: false);
        Assert.Contains("远程", Assert.Single(_queue.History).Step);

        var gaps = new (Capacity Capacity, string Reason)[]
        {
            (Capable with { AllowBoot = false }, "未允许"),
            (Capable with { Graphics = false }, "图形"),
            (Capable with { WindowsX64 = false }, "Windows"),
            (Capable with { FreeMb = Protocol.MemoryMb - 1 }, "内存"),
            (Capable with { DiskMb = Capable.RequiredDiskMb - 1 }, "磁盘"),
            (Capable with { RequiredDiskMb = 0, DiskMb = 511 }, "磁盘"),
            (Capable with { RuntimeSha256 = WrongHash }, "依赖锁")
        };
        foreach (var (capacity, reason) in gaps)
        {
            var response = Poll("remote", capacity);
            Assert.Equal("wait", response.Action);
            Assert.Contains(reason, response.Reason);
            var queued = Assert.Single(_queue.Pending);
            Assert.Null(queued.Owner);
            Assert.Equal("QUEUED", queued.View.Status);
            Assert.Equal(response.Reason, queued.View.Step);
        }
        var offered = Offer("remote");
        Assert.Equal(job.View.Id, offered.JobId);
        Assert.Equal(1, offered.Attempt);
    }

    [Fact]
    public void RepeatedPollRechecksCapacityBeforeHandingOutAnUnclaimedOffer()
    {
        Enqueue();
        Offer("first");
        Assert.Equal("wait", Poll("first", Capable with { FreeMb = 0 }).Action);
        Assert.Equal("wait", Poll("first", Capable with { AllowBoot = false }).Action);
        Assert.Equal("QUEUED", Assert.Single(_queue.Pending).View.Status);
    }

    [Fact]
    public void UnclaimedOfferExpiresWithoutCleanupAndCannotStartAfterReassignment()
    {
        Enqueue();
        var first = Offer("first");
        Assert.Equal(first, Offer("first"));
        Assert.Equal("stop", Send(first, "heartbeat").Action);
        Assert.Equal("stop", Send(first, "finish", Replay(first)).Action);
        Assert.Null(_queue.FindFile(first.Node, Plan.Release.Sha256));
        _clock.Advance(14);
        _queue.Tick(false);
        Assert.Equal("wait", Poll("second").Action);
        _clock.Advance(1);
        _queue.Tick(false);
        var next = Start("second");
        Assert.Equal(first.JobId, next.JobId);
        Assert.Equal(first.Attempt + 1, next.Attempt);
        Assert.NotEqual(first.RunId, next.RunId);
        Assert.Equal("stop", Send(first, "start").Action);
        Assert.Equal(next, Assert.Single(_queue.Pending).Owner);
    }

    [Fact]
    public void RunningAttemptMustConfirmCleanupAfterLeaseExpires()
    {
        Enqueue();
        var first = Start("first");
        var sha = Plan.Release.Sha256;
        Assert.Null(_queue.FindFile("second", sha));
        Assert.Null(_queue.FindFile("first", WrongHash));
        _clock.Advance(Protocol.LeaseSeconds - 1);
        Assert.Equal("continue", Send(first, "heartbeat").Action);
        _clock.Advance(Protocol.LeaseSeconds - 1);
        Assert.Equal(_prepared.Sources[sha], _queue.FindFile("first", sha));
        _clock.Advance(1);
        _queue.Tick(true);
        Assert.Null(_queue.FindFile("first", sha));
        Assert.Contains("清理", Assert.Single(_queue.Pending).View.Step);
        Assert.Equal("stop", Send(first, "heartbeat").Action);
        Assert.Equal("stop", Send(first, "finish", Replay(first)).Action);
        Assert.Equal("stop", _queue.Exchange("second", new("cleaned", Task: first)).Action);
        Assert.Equal("wait", Poll("second").Action);
        Assert.Equal("ack", Send(first, "cleaned").Action);
        var next = Start("second");
        Assert.Equal(2, next.Attempt);
        Assert.Equal("stop", Send(first, "cleaned").Action);
        Assert.Equal("stop", Send(first, "finish", Replay(first)).Action);
        Assert.Equal("stop", Send(next, "finish", Replay(first)).Action);
        Assert.Equal(next, Assert.Single(_queue.Pending).Owner);
        Assert.Equal("PASS", Send(next, "finish", Replay(next)).Reason);
    }

    [Fact]
    public void RestartKeepsRunningOwnerAndDuplicateReturnDoesNotRewriteReport()
    {
        var id = Enqueue();
        var task = Start("first");
        Restart();
        Assert.Equal(task, Assert.Single(_queue.Pending).Owner);
        _queue.Ready(id, _prepared);
        Assert.Equal("wait", Poll("second").Action);
        Assert.Equal("continue", Send(task, "heartbeat").Action);
        var replay = Replay(task);
        var accepted = Send(task, "finish", replay);
        Assert.Equal(new Reply("ack", Reason: "PASS"), accepted);
        var view = Assert.Single(_queue.History);
        var reportPath = Path.ChangeExtension(view.ReportPath, ".json");
        var original = File.ReadAllText(reportPath);
        using var report = JsonDocument.Parse(original);
        Assert.Equal(1, report.RootElement.GetProperty("results").GetArrayLength());
        Assert.Equal(0, report.RootElement.GetProperty("exit_code").GetInt32());
        Assert.Equal(replay.FrameSha256, Protocol.Hash(File.ReadAllBytes(Path.Combine(view.EvidencePath, "boot.png"))));

        Restart();
        Assert.Empty(_queue.Pending);
        Assert.Equal(accepted, Send(task, "finish", replay));
        Assert.Equal("stop", Send(task, "finish", replay with { Task = task with { Attempt = 2 } }).Action);
        Assert.Equal(view, Assert.Single(JobStore.Read(_root.FullName)).View);
        Assert.Equal(original, File.ReadAllText(reportPath));
    }

    [Fact]
    public void ArchivedEvidenceIsBoundToItsReceiptAndCannotPassTwice()
    {
        Enqueue();
        var first = Start("node");
        var original = Replay(first);
        Assert.Equal("PASS", Send(first, "finish", original).Reason);
        var record = Assert.Single(JobStore.Read(_root.FullName));
        Assert.Equal(first, SessionManifest.Replay(record).Task);
        var changed = original with { ExitCode = 1 };
        Assert.Equal("stop", Send(first, "finish", changed).Action);
        Assert.Throws<InvalidDataException>(() => SessionManifest.Replay(record with { Receipt = WrongHash }));
        var frame = Path.Combine(record.View.EvidencePath, "boot.png");
        File.WriteAllBytes(frame, original.Frame[..^1]);
        Assert.Throws<InvalidDataException>(() => SessionManifest.Replay(record));
        Restart();
        Enqueue();
        var second = Start("node");
        Assert.Equal("FAIL", Send(second, "finish", Replay(second)).Reason);
    }

    [Fact]
    public void RestartBlocksChangedArtifactsInsteadOfSubstitutingAnotherBuild()
    {
        var id = Enqueue();
        Restart();
        Assert.Equal("wait", Poll("node").Action);
        var changed = Plan with { Driver = Plan.Driver with { Sha256 = WrongHash } };
        _queue.Ready(id, _prepared with { Plan = changed });
        Assert.Equal("BLOCKED", Assert.Single(_queue.History).Status);
        Assert.Empty(_queue.Pending);
        Assert.Equal("wait", Poll("node").Action);
    }

    [Theory]
    [InlineData("frame-digest")]
    [InlineData("log-digest")]
    [InlineData("release")]
    [InlineData("wrong-run")]
    [InlineData("missing-frame")]
    [InlineData("unfiltered-log")]
    public void InvalidEvidenceCannotPassEvenWhenOtherFieldsMatch(string issue)
    {
        Enqueue();
        var task = Start("node");
        var original = Replay(task);
        var invalid = issue switch
        {
            "frame-digest" => original with { FrameSha256 = WrongHash },
            "log-digest" => original with { LogSha256 = WrongHash },
            "release" => BootResult.Create(task, 0, original.Log.Replace(Plan.Release.Sha256, WrongHash), original.Frame),
            "wrong-run" => BootResult.Create(task, 0, original.Log.Replace(task.RunId, Field("session_id")), original.Frame),
            "missing-frame" => BootResult.Create(task, 0, original.Log, []),
            "unfiltered-log" => BootResult.Create(task, 0, original.Log + "[CHAT] private\n", original.Frame),
            _ => throw new ArgumentException(issue)
        };
        Assert.Equal(new Reply("ack", Reason: "FAIL"), Send(task, "finish", invalid));
        Assert.Equal("FAIL", Assert.Single(_queue.History).Status);
        Assert.NotEqual("PASS", Send(task, "finish", original).Reason);
        Assert.Equal("FAIL", Assert.Single(JobStore.Read(_root.FullName)).View.Status);
    }

    [Theory]
    [InlineData(true, "BLOCKED")]
    [InlineData(false, "CANCELLED")]
    public void RevocationOrCancellationOnlyStopsTheTargetSession(bool revoke, string expected)
    {
        var id = Enqueue();
        Enqueue();
        var first = Start("first");
        var second = Start("second");
        Assert.Equal(id, first.JobId);
        Assert.NotEqual(first.JobId, second.JobId);
        if (revoke) _queue.Revoke(first.Node);
        else _queue.Cancel(id);
        Assert.Equal("stop", Send(first, "heartbeat").Action);
        Assert.Equal("stop", Send(first, "finish", Replay(first)).Action);
        Assert.Null(_queue.FindFile(first.Node, Plan.Release.Sha256));
        Assert.Equal(expected, _queue.History.Single(j => j.Id == id).Status);
        Assert.Equal(second, Assert.Single(_queue.Pending).Owner);
        Assert.Equal("continue", Send(second, "heartbeat").Action);
    }

    [Fact]
    public void MissingExitCodeCannotBeInterpretedAsSuccessfulExit()
    {
        Enqueue();
        var result = JsonSerializer.SerializeToNode(Replay(Start("node")), Protocol.Json)!.AsObject();
        Assert.True(result.Remove("exitCode"));
        Assert.Throws<JsonException>(() => Protocol.Decode<BootResult>(result.ToJsonString()));
    }

    [Fact]
    public void ActiveStorePermitsReadOnlyStatusButExcludesASecondController()
    {
        var id = Enqueue();
        var task = Start("node");
        Assert.Throws<IOException>(() =>
        {
            using var other = new JobStore(_root.FullName);
        });
        var saved = Assert.Single(JobStore.Read(_root.FullName));
        Assert.Equal(id, saved.View.Id);
        Assert.Equal(task, saved.Owner);
        Assert.Equal("RUNNING", saved.View.Status);
    }

    [Fact]
    public void WorkerRejectsInvalidIdentitiesAndPlansEvenWhenDigestIsRecomputed()
    {
        Enqueue();
        var task = Offer("node");
        void Reject(Assignment value) => Assert.Throws<InvalidDataException>(() => value.Validate(task.Node, Plan.RuntimeSha256));
        Reject(task with { Node = "other" });
        Reject(task with { RunId = "../escape" });
        Reject(task with { Attempt = 0 });
        Reject(task with { JobId = "not-a-guid" });
        Reject(task with { PlanId = WrongHash });
        foreach (var plan in new[]
        {
            Plan with { Target = "unknown" }, Plan with { RuntimeSha256 = WrongHash },
            Plan with { Driver = Plan.Release }, Plan with { CoreSha256 = "bad" },
            Plan with { Release = Plan.Release with { Sha256 = "bad" } },
            Plan with { Driver = Plan.Driver with { Size = 0 } }
        })
            Reject(task with { Plan = plan, PlanId = Protocol.Digest(plan) });
        Assert.Throws<JsonException>(() => Protocol.Decode<Request>("""{"action":"poll","command":"unsupported"}"""));
        Assert.Throws<JsonException>(() => Protocol.Decode<Request>("""{"action":"poll","action":"start"}"""));
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(recursive: true);
    }
}
