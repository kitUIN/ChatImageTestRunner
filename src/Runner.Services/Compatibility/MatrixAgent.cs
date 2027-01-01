using Runner.Core;
using Runner.Worker;

namespace Runner.Services.Compatibility;

internal delegate Task<MatrixReply> MatrixExchange(MatrixRequest message, CancellationToken ct);

internal sealed class MatrixAgent(RunnerHost host, MatrixRuntime runtime, string node, int parallel, MatrixExchange exchange)
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(35);
    private readonly BootExecutor environment = new(host.DataDir);
    private string Outbox => Path.Combine(host.DataDir, "matrix-outbox", node);
    private int disconnected;

    public string? Blocker(MatrixItem item)
    {
        if (node == "local" && !host.LocalEnabled) return "本机执行已关闭";
        if (runtime.Missing.TryGetValue(item.Id, out var missing)) return missing;
        if (!runtime.Capabilities.ContainsKey(item.Id)) return "本机未配置此分项";
        if (!MatrixRuntime.Authorized(host, item)) return item.Layer switch
        {
            "L2" => "本机未允许客户端",
            "L3" => "需要本机专服许可和有效 EULA 授权",
            _ => "需要本机客户端、专服、联机许可和有效 EULA 授权"
        };
        int memory = MatrixRuntime.Memory(item);
        if (memory > host.MemoryLimitMb) return $"本机内存预算不足，需要 {memory} MiB";
        if (item.Layer != "L3" && !environment.Inspect(true, host.MemoryLimitMb).Graphics)
            return "本机缺少交互式图形会话";
        return null;
    }

    // A poll admits at most one additional session. Recompute the budget after every
    // launch, including jobs that have not yet allocated their full JVM heaps.
    internal MatrixPoll Poll(CompatCapacity sample, IReadOnlyCollection<MatrixItem> active)
    {
        int used = active.Sum(MatrixRuntime.Memory);
        var budget = host.Budget;
        long memory = Math.Min(host.MemoryLimitMb, sample.FreeMb - budget.ReserveMemory) - used;
        long disk = sample.DiskMb - budget.ReserveDisk - active.Sum(MatrixBudget.Disk);
        var layers = new HashSet<string>();
        var unavailable = new Dictionary<string,string>();
        foreach (var item in runtime.Capabilities.Keys.Select(id => runtime.Items[id]).DistinctBy(i => i.Layer))
        {
            var reason = host.Paused ? "节点暂停" : Blocker(item) ?? budget.Limit(item, sample, active.Count,
                parallel, active.Count(i => i.Layer != "L3"), memory, disk);
            if (reason == null) layers.Add(item.Layer);
            else unavailable[item.Layer] = reason;
        }
        var capabilities = runtime.Capabilities.Where(pair => layers.Contains(runtime.Items[pair.Key].Layer) &&
            !active.Any(a => a.Id == pair.Key)).ToDictionary();
        NodeHealth? health = null;
        if (runtime.EnvironmentPack is { } pack)
        {
            string[] Check(string folder) => runtime.Capabilities.Where(p => File.Exists(Path.Combine(host.DataDir,
                folder, p.Value.EnvironmentHash!)) && (folder == "objects" || File.ReadAllText(Path.Combine(host.DataDir,
                    folder, p.Value.EnvironmentHash!)) == p.Value.Fingerprint)).Select(p => p.Key).ToArray();
            health = new(environment.Inspect(true, host.MemoryLimitMb).Graphics, host.EulaAccepted, host.AllowServer,
                host.AllowNetwork, host.MemoryLimitMb, pack.Index.Profiles.Values.Select(p => p.Java).Distinct().ToArray(),
                runtime.Capabilities.Keys.Select(i => runtime.Items[i].Case).Distinct().ToArray(),
                Check("objects"), unavailable, Check("prepared"), Check("launched"));
        }
        return new(runtime.Plan.PlanHash, runtime.Plan.ManifestHash, capabilities, layers.ToArray(), sample, health);
    }

    private static bool IsId(string value) => value is { Length: 32 } && Guid.TryParseExact(value, "N", out var id)
        && id != Guid.Empty && value == id.ToString("N");

    internal bool Accepts(MatrixLease lease, MatrixPoll poll) =>
        lease is { Id.Length: > 0, Runtime: not null, Attempt: > 0 } &&
        lease.Node == node && IsId(lease.Batch) && IsId(lease.Challenge) &&
        runtime.Items.TryGetValue(lease.Id, out var item) && poll.Layers.Contains(item.Layer) &&
        poll.Capabilities.TryGetValue(lease.Id, out var offered) && offered == lease.Runtime &&
        runtime.Capabilities.TryGetValue(lease.Id, out var pinned) && offered == pinned &&
        pinned.ValidFor(item, Protocol.Digest(item)) && !host.Paused && Blocker(item) == null;

    public async Task RunAsync(CancellationToken ct, bool once = false)
    {
        if (ct.IsCancellationRequested) return;
        var sampler = new CompatSampler(host.DataDir);
        await ScheduleAsync(sampler.Read, (lease, token) => runtime.ExecuteAsync(host, lease, token), ct, once);
    }

    internal async Task ScheduleAsync(Func<CompatCapacity> sample,
        Func<MatrixLease, CancellationToken, Task<MatrixReturn>> execute, CancellationToken ct, bool once = false)
    {
        try { await LoopAsync(sample, execute, ct, once); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task LoopAsync(Func<CompatCapacity> sample,
        Func<MatrixLease, CancellationToken, Task<MatrixReturn>> execute, CancellationToken ct, bool once)
    {
        if (node != "local" && !IsId(node)) throw new ArgumentException("矩阵节点编号无效");
        if (parallel is < 1 or > 256) throw new ArgumentOutOfRangeException(nameof(parallel));
        Directory.CreateDirectory(Outbox);
        var seen = new HashSet<string>();
        foreach (var file in new DirectoryInfo(Outbox).EnumerateFiles("*.json"))
        {
            ct.ThrowIfCancellationRequested();
            if (file.Length is 0 or > 1024 * 1024 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("待回传矩阵记录无效");
            var request = Protocol.Decode<MatrixRequest>(await File.ReadAllTextAsync(file.FullName, ct));
            if (request is not { Action: "finish", Lease: { } lease, Result: not null, Poll: null } ||
                lease.Node != node || !IsId(lease.Batch) || !IsId(lease.Challenge) ||
                file.Name != lease.Challenge + ".json" || !seen.Add(lease.Challenge))
                throw new InvalidDataException("待回传矩阵记录与节点或租约不符");
            await DeliverAsync(request, file.FullName, ct);
            if (once) return;
        }

        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new Dictionary<Task, MatrixItem>();
        try
        {
            await Task.Delay(750, ct);
            while (!ct.IsCancellationRequested)
            {
                foreach (var done in running.Keys.Where(t => t.IsCompleted).ToArray())
                {
                    running.Remove(done);
                    await done;
                    if (running.Count == 0 && node != "local" && runtime.EnvironmentPack != null)
                        ManagedEnvironment.ReleaseTemporaryMemory();
                }
                var poll = Poll(sample(), running.Values);
                var offer = await SendAsync(new("poll", poll), ct);
                if (offer?.Action == "refresh" && running.Count == 0) return;
                if (offer is { Action: "offer", Lease: { } lease } && Accepts(lease, poll) && seen.Add(lease.Challenge)
                    && await StartAsync(lease, poll, ct))
                {
                    // Hashing the installation and staging a server can be synchronous.
                    // Keep admission and all other leases' heartbeats independent of it.
                    var task = Task.Run(() => ExecuteAsync(lease, execute, shutdown.Token));
                    running.Add(task, runtime.Items[lease.Id]);
                    if (once) { await task; return; }
                }
                await Task.Delay(Interval, ct);
            }
        }
        finally
        {
            await shutdown.CancelAsync();
            try { await Task.WhenAll(running.Keys); }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        }
    }

    private async Task<bool> StartAsync(MatrixLease lease, MatrixPoll poll, CancellationToken ct)
    {
        // Repeating the same start is safe when the controller committed it but the
        // acknowledgement was lost. Never run anything until it returns continue.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Silence);
        try
        {
            while (Accepts(lease, poll))
            {
                var reply = await SendAsync(new("start", Lease: lease), limit.Token);
                if (reply?.Action == "continue") return true;
                if (reply?.Action == "stop") break;
                await Task.Delay(Interval, limit.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested) { }
        return false;
    }

    private async Task<MatrixReply?> SendAsync(MatrixRequest message, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var response = await exchange(message, timeout.Token).WaitAsync(timeout.Token);
            if (Interlocked.Exchange(ref disconnected, 0) != 0) Console.Error.WriteLine("矩阵通信已恢复");
            return response;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            ct.ThrowIfCancellationRequested();
            if (node == "local") throw;
            if (Interlocked.Exchange(ref disconnected, 1) == 0)
                Console.Error.WriteLine($"矩阵通信中断，正在重连（{e.GetType().Name}）");
            return null;
        }
    }

    private async Task ExecuteAsync(MatrixLease lease, Func<MatrixLease, CancellationToken, Task<MatrixReturn>> execute,
        CancellationToken ct)
    {
        var item = runtime.Items[lease.Id];
        using var execution = CancellationTokenSource.CreateLinkedTokenSource(ct);
        execution.CancelAfter(Silence);
        using var monitor = CancellationTokenSource.CreateLinkedTokenSource(execution.Token);
        var heartbeat = HeartbeatAsync();
        MatrixReturn result;
        try
        {
            execution.Token.ThrowIfCancellationRequested();
            if (node != "local") Console.Error.WriteLine($"{lease.Batch} {lease.Id} #{lease.Attempt} RUNNING");
            result = Blocker(item) is { } reason ? new("BLOCKED", reason) : await execute(lease, execution.Token);
        }
        catch (OperationCanceledException) when (execution.IsCancellationRequested)
        {
            result = new("CANCELLED", "节点已停止执行");
        }
        finally
        {
            await monitor.CancelAsync();
            await heartbeat;
        }

        // Commit only after the owned process tree has been cleaned up. A crash
        // before the acknowledgement must not lose the receipt.
        var request = new MatrixRequest("finish", Lease: lease, Result: result);
        var path = Path.Combine(Outbox, lease.Challenge + ".json");
        using (var file = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(request, Protocol.Json));
            file.Flush(true);
        }
        File.Move(path + ".tmp", path);
        if (node != "local") Console.Error.WriteLine($"{lease.Batch} {lease.Id} #{lease.Attempt} {result.Status}");
        await DeliverAsync(request, path, ct);

        async Task HeartbeatAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(Interval);
                while (await timer.WaitForNextTickAsync(monitor.Token))
                {
                    if (!MatrixRuntime.Authorized(host, item) || node == "local" && !host.LocalEnabled) break;
                    var reply = await SendAsync(new("heartbeat", Lease: lease), monitor.Token);
                    if (reply?.Action == "continue") execution.CancelAfter(Silence);
                    else if (reply?.Action == "stop") break;
                }
                await execution.CancelAsync();
            }
            catch (OperationCanceledException) when (monitor.IsCancellationRequested) { }
        }
    }

    private async Task DeliverAsync(MatrixRequest request, string path, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var response = await SendAsync(request, ct);
            if (response?.Action is "ack" or "stop")
            {
                File.Delete(path);
                return;
            }
            await Task.Delay(Interval, ct);
        }
    }
}
