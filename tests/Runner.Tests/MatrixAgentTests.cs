using Runner.Core;
using Runner.Services;
using Runner.Services.Compatibility;

namespace Runner.Tests;

public sealed class MatrixAgentTests : MatrixFixture
{
    private static readonly CompatCapacity Idle = new(16, 1, 32768, 32768);
    private readonly MatrixRuntime runtime;
    private readonly MatrixLease lease;
    private readonly string node = Guid.NewGuid().ToString("N");
    private string Pending => Path.Combine(root.FullName, "data", "matrix-outbox", node, lease.Challenge + ".json");

    public MatrixAgentTests()
    {
        runtime = new(new(Csv, Manifest), "V33", false, default);
        // Supply simulated capabilities. Only the injected session delegate runs in these tests.
        runtime.Missing.Clear();
        foreach (var item in runtime.Plan.Items)
            runtime.Capabilities.Add(item.Id, new(Protocol.Digest(item), Protocol.Digest(item.Id), false));
        lease = new(Guid.NewGuid().ToString("N"), "V33", node, 1, Guid.NewGuid().ToString("N"), runtime.Capabilities["V33"]);
    }

    private RunnerHost CreateHost()
    {
        var host = new RunnerHost(Path.Combine(root.FullName, "data"), localEnabled: false, deferController: true)
            { AllowServer = true, AllowNetwork = true, MemoryLimitMb = 16384 };
        host.SetEulaConsent(true);
        return host;
    }

    [Fact]
    public async Task DynamicAdmissionUsesTheFullSessionCostAndRechecksPermissionBeforeAccepting()
    {
        await using var host = CreateHost();
        var agent = new MatrixAgent(host, runtime, node, 3, (_, _) => throw new InvalidOperationException());
        var poll = agent.Poll(Idle, []);
        Assert.True(agent.Accepts(lease, poll));
        Assert.False(agent.Accepts(lease with { Node = "local" }, poll));
        Assert.False(agent.Accepts(lease with { Batch = "stale" }, poll));
        Assert.False(agent.Accepts(lease with { Challenge = "../path" }, poll));
        Assert.False(agent.Accepts(lease with { Runtime = lease.Runtime with { Fingerprint = Protocol.Digest("other") } }, poll));
        Assert.False(agent.Accepts(lease, poll with { Layers = ["L2"] }));
        Assert.Empty(agent.Poll(Idle with { CpuPercent = 95 }, []).Layers);
        Assert.Empty(agent.Poll(Idle with { DiskMb = 5119 }, []).Layers);
        Assert.Empty(agent.Poll(Idle with { FreeMb = 6655 }, []).Layers);
        var graphical = runtime.Items["V33.network.V33"];
        Assert.Equal(new[] { "L3" }, agent.Poll(Idle, [graphical]).Layers);
        host.MemoryLimitMb = 8191;
        Assert.Empty(agent.Poll(Idle, [graphical]).Layers);
        host.MemoryLimitMb = 8192;
        Assert.Equal(new[] { "L3" }, agent.Poll(Idle, [graphical]).Layers);
        Assert.DoesNotContain("V33", agent.Poll(Idle, [runtime.Items["V33"]]).Capabilities.Keys);
        host.Paused = true;
        Assert.Empty(agent.Poll(Idle, []).Layers);
        host.Paused = false;
        host.SetEulaConsent(false);
        Assert.False(agent.Accepts(lease, poll));
        Assert.Contains("EULA", agent.Blocker(runtime.Items["V33"]));
        host.AllowClient = false;
        Assert.Empty(agent.Poll(Idle, []).Layers);
    }

    [Theory]
    [InlineData("ack")]
    [InlineData("stop")]
    public async Task OncePersistsBeforeDeliveryAndReplaysOnlyUnconfirmedWork(string response)
    {
        await using var host = CreateHost();
        using var interrupted = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var messages = new List<string>();
        string? staged = null;
        Task<MatrixReply> Send(MatrixRequest request, CancellationToken ct)
        {
            messages.Add(request.Action);
            if (request.Action == "poll") return Task.FromResult(new MatrixReply("offer", lease));
            if (request.Action == "start") return Task.FromResult(new MatrixReply("continue"));
            staged = File.ReadAllText(Pending);
            interrupted.Cancel();
            return Task.FromResult(new MatrixReply("wait"));
        }
        int starts = 0;
        Task<MatrixReturn> Run(MatrixLease assignment, CancellationToken ct)
        {
            Assert.Equal(lease, assignment);
            starts++;
            return Task.FromResult(new MatrixReturn("FAIL", "test"));
        }
        await new MatrixAgent(host, runtime, node, 2, Send).ScheduleAsync(() => Idle, Run, interrupted.Token, once: true);
        Assert.Equal(new[] { "poll", "start", "finish" }, messages);
        Assert.Equal(staged, File.ReadAllText(Pending));
        var pending = Protocol.Decode<MatrixRequest>(staged!);
        Assert.Equal(lease, pending.Lease);
        Assert.Equal("test", pending.Result?.Detail);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MatrixRequest? replayed = null;
        var restarted = new MatrixAgent(host, runtime, node, 2, (request, _) =>
        {
            replayed = request;
            return Task.FromResult(new MatrixReply(response));
        });
        await restarted.ScheduleAsync(() => Idle, Run, deadline.Token, once: true);
        Assert.Equal(pending, replayed);
        Assert.False(File.Exists(Pending));
        Assert.Equal(1, starts);
    }

    [Fact]
    public async Task LeaseStopCancelsExecutionAndWaitsForCleanupBeforeFinish()
    {
        await using var host = CreateHost();
        bool cleaned = false, stopped = false, confirmed = false;
        Task<MatrixReply> Send(MatrixRequest request, CancellationToken ct)
        {
            if (request.Action == "poll") return Task.FromResult(new MatrixReply("offer", lease));
            if (request.Action == "start") return Task.FromResult(new MatrixReply("continue"));
            if (request.Action == "heartbeat")
            {
                stopped = request.Lease == lease;
                return Task.FromResult(new MatrixReply("stop"));
            }
            confirmed = cleaned && request.Result?.Status == "CANCELLED";
            return Task.FromResult(new MatrixReply("stop"));
        }
        async Task<MatrixReturn> Execute(MatrixLease assignment, CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { await Task.Delay(20); cleaned = true; }
            throw new InvalidOperationException("Session must be cancelled");
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        await new MatrixAgent(host, runtime, node, 1, Send).ScheduleAsync(() => Idle, Execute, deadline.Token, once: true);
        Assert.True(stopped && cleaned && confirmed);
        Assert.False(File.Exists(Pending));
    }

    [Fact]
    public async Task WorkerShutdownWaitsForTheSessionAndRetainsUnconfirmedCancellation()
    {
        await using var host = CreateHost();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        bool cleaned = false;
        Task<MatrixReply> Exchange(MatrixRequest request, CancellationToken token) =>
            Task.FromResult(request.Action == "poll" ? new MatrixReply("offer", lease) : new MatrixReply("continue"));
        async Task<MatrixReturn> Execute(MatrixLease assignment, CancellationToken token)
        {
            stop.Cancel();
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { await Task.Delay(20); cleaned = true; }
            throw new InvalidOperationException("Session must be cancelled");
        }
        await new MatrixAgent(host, runtime, node, 2, Exchange).ScheduleAsync(() => Idle, Execute, stop.Token);
        Assert.True(cleaned);
        var pending = Protocol.Decode<MatrixRequest>(File.ReadAllText(Pending));
        Assert.Equal(lease, pending.Lease);
        Assert.Equal("CANCELLED", pending.Result?.Status);
    }

    [Fact]
    public async Task PendingRecordForADifferentNodeIsNeverSentOrDeleted()
    {
        await using var host = CreateHost();
        Directory.CreateDirectory(Path.GetDirectoryName(Pending)!);
        var request = new MatrixRequest("finish", Lease: lease with { Node = "local" }, Result: new("FAIL", "test"));
        File.WriteAllText(Pending, Protocol.Encode(request));
        bool sent = false;
        var agent = new MatrixAgent(host, runtime, node, 2, (_, _) => { sent = true; return Task.FromResult(new MatrixReply("stop")); });
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            agent.ScheduleAsync(() => Idle, (_, _) => throw new InvalidOperationException(), default, once: true));
        Assert.False(sent);
        Assert.True(File.Exists(Pending));
    }

    [Fact]
    public async Task CancellingAnIdleLocalAgentDoesNotReplaceTheCoordinatorsFinalResult()
    {
        await using var host = CreateHost();
        host.LocalEnabled = true;
        var agent = new MatrixAgent(host, runtime, "local", 1, (_, _) => Task.FromResult(new MatrixReply("wait")));
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
        await agent.ScheduleAsync(() => Idle, (_, _) => throw new InvalidOperationException(), cancel.Token);
        Assert.True(cancel.IsCancellationRequested);
    }
}
