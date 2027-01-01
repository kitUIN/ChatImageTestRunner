using Runner.Core;

namespace Runner.Services.Compatibility;

internal sealed record MatrixPoll(string PlanHash, string ManifestHash, Dictionary<string, MatrixCapability> Capabilities,
    string[] Layers, CompatCapacity Resources, NodeHealth? Health = null);
internal sealed record MatrixReturn(string Status, string Detail, byte[]? Receipt = null,
    string? Diagnostic = null, Artifact? Archive = null, string? Stage = null);
internal sealed record MatrixRequest(string Action, MatrixPoll? Poll = null, MatrixLease? Lease = null, MatrixReturn? Result = null, string[]? Missing = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    DiscoverySignal? Discovery = null)
{
    public const string Prefix = "matrix/1 ";
}
internal sealed record MatrixReply(string Action, MatrixLease? Lease = null, string? Reason = null, EnvironmentOffer? Environment = null);

internal sealed class MatrixCoordinator
{
    private sealed record Active(MatrixRow Row, DateTimeOffset Expires, bool Started);
    private readonly string dataDir;
    private readonly Lock gate = new();
    private readonly MatrixRuntime runtime;
    private readonly MatrixSettings settings;
    private readonly MatrixJournal log;
    private readonly TimeProvider clock;
    private readonly bool remote;
    private readonly Dictionary<string, Active> active = [];
    private readonly Dictionary<string, (MatrixLease Lease, DateTimeOffset Until)> retiring = [];
    private readonly Dictionary<string, DateTimeOffset> pending = [];
    private readonly Dictionary<string, DateTimeOffset> seen = [];
    private readonly Dictionary<string, int> attempts = [];
    private readonly Dictionary<string, string> hashes;
    private readonly DateTimeOffset discovery;
    private readonly HashSet<string> admittedRemote = [];
    private readonly List<MatrixLease> verifiedRemote = [];
    private bool remoteStarted;
    private DateTimeOffset lastProgress;
    private bool closed;
    private readonly Dictionary<string, (double Duration, double PeakMemory)> history = [];
    private readonly Dictionary<string, int> failures = [];
    internal string? PauseReason { get; private set; }
    private string? mismatch;
    private Exception? fault;
    public string Batch => log.Batch;
    public bool AwaitingCleanup { get { lock (gate) return retiring.Count != 0; } }
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    public string? NodeStatus(string node)
    {
        lock (gate)
        {
            if (clock.GetUtcNow() - seen.GetValueOrDefault(node) >= Lifetime) return null;
            var work = active.Values.Where(a => a.Row.Lease?.Node == node).Select(a => a.Row.Id).ToArray();
            return work.Length == 0 ? "矩阵节点在线" : $"矩阵执行中 · {string.Join(", ", work)}";
        }
    }

    public MatrixCoordinator(string dataDir, MatrixRuntime runtime, MatrixSettings settings, bool remote,
        string? resume = null, bool retryFailed = false, TimeProvider? clock = null)
    {
        settings.Validate();
        if (settings.RequireRemote && !remote) throw new ArgumentException("要求远端参与时需启用节点监听");
        if (retryFailed && resume == null) throw new ArgumentException("重试须指定原矩阵批次");
        this.dataDir = dataDir;
        this.clock = clock ?? TimeProvider.System;
        this.runtime = runtime;
        this.remote = remote;
        this.settings = settings;
        hashes = runtime.Items.ToDictionary(p => p.Key, p => Protocol.Digest(p.Value));
        lastProgress = this.clock.GetUtcNow();
        discovery = lastProgress.AddSeconds(remote ? settings.DiscoverySeconds : 0);
        log = new(dataDir, runtime, resume, lastProgress);
        if (runtime.EnvironmentPack != null)
        {
            foreach (var key in runtime.Capabilities.Values.Select(c => c.ItemHash).Distinct())
            {
                var file = Path.Combine(dataDir,"timings",key+".json");
                if (!File.Exists(file)) continue;
                try
                {
                    if (Protocol.Decode<double[]>(File.ReadAllText(file)) is [var duration, var peak])
                        history[key] = (duration,peak);
                }
                catch (Exception e) when (e is IOException or System.Text.Json.JsonException) { }
            }
        }
        foreach (var item in runtime.Plan.Items.Where(i => i.Blocker == null))
        {
            var row = log.Last(item.Id);
            if (row.Status == "PASS")
            {
                // The journal has rechecked this batch's receipt. An imported pass
                // cannot establish remote participation, nor can a disconnected node.
                if (settings.RequireRemote && row is { Unstable:false, Retry:false, ReusedFrom:null,
                        Lease: { Node: not "local" } lease }) verifiedRemote.Add(lease);
                continue;
            }
            if (row.Status == "RUNNING")
            {
                // A controller restart fences the old worker by the original lease.
                // Give it time to reconnect or stop before another machine takes over.
                var lease = row.Lease!;
                bool waitingForReceipt = lease.Node != "local" ||
                    File.Exists(Path.Combine(dataDir, "matrix-outbox", "local", lease.Challenge + ".json"));
                if (waitingForReceipt)
                    active.Add(item.Id, new(row, lastProgress + Lifetime, true));
                else
                {
                    log.Record(row with { Status = "CANCELLED", Detail = "上次运行中断，重新派发", Ended = lastProgress });
                    pending[item.Id] = lastProgress;
                }
            }
            else if (row.Status is "NOT_RUN" or "CANCELLED" or "BLOCKED" || row.Retry || retryFailed)
                pending[item.Id] = lastProgress;
            attempts[item.Id] = retryFailed || row.Status is "CANCELLED" or "RUNNING" ? 0 : row.Attempts;
        }
        log.Publish(lastProgress, active.Count + pending.Count == 0 ? null : "RUNNING");
    }

    internal string? Find(string node, string sha)
    {
        lock (gate) return closed ? null : runtime.EnvironmentPack?.Find(sha,
            active.Values.Where(a => a.Started && a.Row.Lease!.Node == node).Select(a => a.Row.Id));
    }

    internal string? Upload(string node, string challenge, string run, string sha, long size)
    {
        lock (gate)
        {
            if (closed || size is <= 0 or > 536870912 || !Protocol.IsSha(sha)) return null;
            var lease = active.Values.FirstOrDefault(a => a.Started && a.Row.Lease?.Node == node &&
                a.Row.Lease.Challenge == challenge)?.Row.Lease;
            return lease != null && MatrixArchive.Run(lease) == run ? MatrixArchive.PathFor(dataDir, lease) : null;
        }
    }

    private void ConfirmParticipant(string node, DateTimeOffset now)
    {
        if (!settings.RequireRemote || node == "local") return;
        admittedRemote.Add(node);
        seen[node] = now;
        remoteStarted = true;
    }

    // The same freshness window as nodes.json. Capacity controls admission to a
    // new lease, never whether a previously admitted worker is still connected.
    private bool HasRemote(DateTimeOffset now) => remoteStarted &&
        admittedRemote.Any(node => seen.TryGetValue(node,out var at) && now - at < Lifetime);

    private void CheckRequiredRemote(DateTimeOffset now)
    {
        if (!settings.RequireRemote || pending.Count == 0 && !active.Values.Any(a => a.Row.Lease?.Node != "local")) return;
        if (remoteStarted && !HasRemote(now))
            PauseReason ??= "REMOTE_LOST · 已无有效远端心跳，停止派发";
        else if (!remoteStarted && now >= discovery)
            PauseReason ??= "REMOTE_REQUIRED · 发现期内没有可接单的已配对 Worker，请先执行 discover";
    }

    public MatrixReply Exchange(string node, MatrixRequest request)
    {
        lock (gate)
        {
            if (request is { Action: "finish", Lease: { } returned } && returned.Node == node &&
                retiring.TryGetValue(returned.Id, out var previous) && previous.Lease == returned)
            {
                retiring.Remove(returned.Id);
                return new("stop");
            }
            if (closed || fault != null || PauseReason != null) return new("stop");
            var now = clock.GetUtcNow();
            try
            {
                CheckRequiredRemote(now);
                if (PauseReason != null) return new("stop");
                Expire(now);
                if (PauseReason != null) return new("stop");
                if (request.Action == "catalog" && runtime.EnvironmentPack is { } pack)
                    return new("catalog", Environment: new(Batch, pack.Identity, runtime.Plan, ManagedEnvironment.AdapterHash, pack.Approval));
                if (request is { Action: "poll", Poll: { } poll, Lease: null, Result: null })
                    return Assign(node, poll, now);
                if (request.Lease is not { } lease || lease.Node != node || lease.Batch != Batch ||
                    !active.TryGetValue(lease.Id, out var live) || live.Row.Lease != lease)
                    return new("stop");
                if (request.Action == "start" || request.Action == "heartbeat" && live.Started)
                {
                    ConfirmParticipant(node,now);
                    active[lease.Id] = live with { Expires = now + Lifetime, Started = true };
                    return new("continue");
                }
                if (request is { Action: "finish", Result: { } result } && live.Started)
                {
                    ConfirmParticipant(node,now);
                    Complete(live.Row, result, now);
                    return new("ack");
                }
                return new("stop");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A persistence failure must also reach the controlling process,
                // even if the triggering request came from a SignalR connection.
                fault = ex;
                throw;
            }
        }
    }

    // Only order candidates. Assign still enforces resource admission, capability pins,
    // stable prerequisites, leases, backoff, and remote participation on every offer.
    internal static IEnumerable<KeyValuePair<string, DateTimeOffset>> PipelineOrder(
        IReadOnlyDictionary<string, DateTimeOffset> pending, IReadOnlyDictionary<string, MatrixItem> items,
        MatrixItem[] running, Func<string, double> score)
    {
        // A second standalone server can leave too little headroom for a two-client group.
        // Fill an idle graphics slot first. When occupied, favour independent server work.
        bool graphicsBusy = running.Any(i => i.Layer != "L3");
        var fanout = pending.Keys.SelectMany(id => MatrixRuntime.Prerequisites(items[id]))
            .GroupBy(id => id).ToDictionary(g => g.Key, g => g.Count());
        return pending.OrderByDescending(p => (items[p.Key].Layer == "L3") == graphicsBusy)
            .ThenByDescending(p => fanout.GetValueOrDefault(p.Key))
            .ThenByDescending(p => score(p.Key));
    }

    private MatrixReply Assign(string node, MatrixPoll poll, DateTimeOffset now)
    {
        if (poll.PlanHash != runtime.Plan.PlanHash || poll.ManifestHash != runtime.Plan.ManifestHash)
        {
            mismatch = "收到不同 CSV 或发行清单的节点注册";
            return new("wait", Reason: "CSV 或发行清单不匹配");
        }
        if (poll.Resources == null || poll.Capabilities.Count > 10000 || poll.Layers.Length > 3 ||
            poll.Layers.Any(layer => layer is not ("L2" or "L3" or "L4"))) return new("stop");
        if (settings.RequireRemote && node != "local" && poll.Capabilities.Any(p =>
                !runtime.Items.TryGetValue(p.Key,out var item) || p.Value == null || !p.Value.ValidFor(item,hashes[p.Key]) ||
                runtime.EnvironmentPack != null && runtime.Capabilities.GetValueOrDefault(p.Key) != p.Value))
            return new("wait",Reason:"节点运行环境与主节点锁定摘要不符");
        seen[node] = now;
        log.Sample(node, now, poll, active.Count);
        if (settings.RequireRemote)
        {
            // Reserve the first start for a matching paired worker. Seeing a socket or
            // receiving a catalog request does not demonstrate execution capacity.
            if (node == "local")
            {
                if (!HasRemote(now)) return new("wait");
            }
            else
            {
                // On resume a previously successful worker must reconnect, authenticate
                // and advertise an exact match for its own verified lease. It may have
                // room for the completed K15 layer but not for a new K16 session yet.
                if (!admittedRemote.Contains(node) && verifiedRemote.Any(lease => lease.Node == node &&
                    poll.Layers.Contains(runtime.Items[lease.Id].Layer) &&
                    poll.Capabilities.GetValueOrDefault(lease.Id) == lease.Runtime))
                    ConfirmParticipant(node,now);
                if (!admittedRemote.Contains(node))
                {
                    bool needsClients = pending.Keys.Any(id => runtime.Items[id].Layer == "L4");
                    if (!pending.Keys.Any(id => (!needsClients || runtime.Items[id].Layer == "L4") &&
                        poll.Layers.Contains(runtime.Items[id].Layer) && poll.Capabilities.ContainsKey(id)))
                        return new("wait");
                }
            }
        }
        if (active.Count + retiring.Count >= settings.MaxParallel || poll.Layers.Length == 0) return new("wait");
        double Priority(string key)
        {
            var item = runtime.Items[key];
            var stats = history.GetValueOrDefault(hashes[key]);
            return (poll.Health?.Cached.Contains(key) == true ? 120 : 0) +
                (stats.Duration > 0 ? stats.Duration : item.Layer == "L4" ? 180 : 60)
                - (stats.PeakMemory > poll.Resources.FreeMb ? 600 : 0);
        }
        IEnumerable<KeyValuePair<string, DateTimeOffset>> candidates = pending;
        if (runtime.EnvironmentPack != null && settings.Strategy == "pipeline")
        {
            var load = active.Values.Where(a => a.Row.Lease?.Node == node)
                .Select(a => runtime.Items[a.Row.Id]).ToArray();
            candidates = PipelineOrder(pending, runtime.Items, load, Priority);
        }
        else if (runtime.EnvironmentPack != null && settings.Strategy == "balanced")
            candidates = pending.OrderByDescending(p => Priority(p.Key));
        foreach (var (id, ready) in candidates)
        {
            var item = runtime.Items[id];
            if (runtime.EnvironmentPack != null && MatrixRuntime.Prerequisites(item).Any(required =>
                log.Last(required) is not { Status: "PASS", Unstable: false })) continue;
            if (now < ready || retiring.ContainsKey(id) || !poll.Layers.Contains(item.Layer) ||
                !poll.Capabilities.TryGetValue(id, out var cap) || cap == null || !cap.ValidFor(item, hashes[id])) continue;
            if (runtime.EnvironmentPack != null && !runtime.Capabilities.ContainsKey(id)) continue;
            if (runtime.Capabilities.TryGetValue(id, out var pinned) && cap != pinned)
            {
                mismatch = "节点运行环境与主节点锁定摘要不符";
                continue;
            }
            var last = log.Last(id);
            if (last.Lease != null && cap != last.Lease.Runtime) continue;
            var lease = new MatrixLease(Batch, id, node, last.Attempts + 1, Guid.NewGuid().ToString("N"), cap);
            var row = new MatrixRow(id, "RUNNING", lease.Attempt, Lease: lease, Started: now);
            log.Record(row);
            active.Add(id, new(row, now + Lifetime, false));
            pending.Remove(id);
            attempts[id]++;
            lastProgress = now;
            Console.Error.WriteLine($"{Batch} {id} #{lease.Attempt} {node} RUNNING");
            return new("offer", lease);
        }
        return new("wait");
    }

    private void Complete(MatrixRow start, MatrixReturn result, DateTimeOffset now)
    {
        var lease = start.Lease!;
        var item = runtime.Items[start.Id];
        byte[]? proof = null;
        string status = result.Status, detail = result.Detail;
        if (status is "PASS" or "PARTIAL")
        {
            try
            {
                var bytes = result.Receipt ?? throw new InvalidDataException("缺少本次尝试的收据");
                lease.Runtime.Verify(item, runtime.Release, lease.Challenge, bytes, status);
                if (lease.Runtime.EnvironmentHash != null)
                    MatrixArchive.Verify(dataDir, lease, result.Archive ?? throw new InvalidDataException("缺少证据包"), bytes);
                proof = bytes;
                detail = status == "PASS" ? "主节点已复核本次收据" : "仅取得部分证据";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                status = "FAIL";
                detail = "主节点拒绝证据，" + ex.Message;
            }
        }
        else if (status is not ("FAIL" or "TIMEOUT" or "BLOCKED" or "CANCELLED") || result.Receipt != null)
        {
            status = "FAIL";
            detail = "未知回传状态或无效证据";
        }
        if (status == "CANCELLED") status = "FAIL"; // Worker cancellation is retryable. Controller cancellation is separate.
        var diagnostic = result.Diagnostic is { } raw ? raw[..Math.Min(16384, raw.Length)] : null;
        var (category, cause) = MatrixFailure.Classify(status, detail + "\n" + diagnostic);
        bool retry = status != "PASS" && attempts[start.Id] <= settings.Retries &&
            category is not ("PRODUCT_FAILURE" or "BLOCKED") &&
            !(runtime.EnvironmentPack != null && cause is "observer" or "proof" or "library");
        if (cause != null && category is not ("PRODUCT_FAILURE" or "BLOCKED"))
        {
            var key = category + "/" + cause;
            failures[key] = failures.GetValueOrDefault(key) + 1;
            if (failures[key] >= settings.CircuitLimit || settings.Strict && !retry && MatrixFailure.Framework(category))
            {
                PauseReason = $"{key} · {failures[key]} 次 · {start.Id}";
                retry = false;
            }
        }
        var end = start with
        {
            Ended = now, Status = status, Detail = detail[..Math.Min(detail.Length, 1024)],
            Category = category, Cause = cause, Diagnostic = diagnostic, Stage = result.Stage, Archive = result.Archive,
            Retry = retry, Unstable = status == "PASS" && log.FailedBefore(start.Id)
        };
        log.Record(end, proof);
        if (runtime.EnvironmentPack != null && status == "PASS")
        {
            var elapsed = (now - start.Started!.Value).TotalSeconds;
            var stats = history.GetValueOrDefault(hashes[item.Id]);
            var value = (stats.Duration == 0 ? elapsed : (stats.Duration*3 + elapsed)/4, log.PeakMemory(lease.Node));
            history[hashes[item.Id]] = value;
            Directory.CreateDirectory(Path.Combine(dataDir,"timings"));
            File.WriteAllText(Path.Combine(dataDir,"timings",hashes[item.Id]+".json"),
                Protocol.Encode(new[] { value.Item1, value.Item2 }));
        }
        active.Remove(start.Id);
        lastProgress = now;
        if (retry) pending.Add(start.Id, now.AddSeconds(Math.Min(30, 1 << Math.Min(5, attempts[start.Id]))));
        Console.Error.WriteLine($"{Batch} {start.Id} #{start.Attempts} {lease.Node} {status}" + (retry ? " · 等待重试" : ""));
    }

    private void Expire(DateTimeOffset now)
    {
        foreach (var (id, retired) in retiring.ToArray())
            if (retired.Until <= now) retiring.Remove(id);
        foreach (var job in active.Values.ToArray())
        {
            if (job.Row.Started!.Value.AddSeconds(settings.JobTimeoutSeconds) <= now)
            {
                // Keep the previous slot reserved until cleanup or lease expiry.
                if (job.Started && job.Expires > now)
                    retiring[job.Row.Id] = (job.Row.Lease!, job.Expires);
                Complete(job.Row, new("TIMEOUT", "单项超过运行时限"), now);
            }
            else if (job.Expires <= now)
                Complete(job.Row, new("FAIL", "租约到期，节点未及时续约或接单"), now);
        }
    }

    public void Revoke(string node)
    {
        lock (gate)
        {
            admittedRemote.Remove(node);
            seen.Remove(node);
            foreach (var job in active.Values.Where(a => a.Row.Lease!.Node == node).ToArray())
            {
                if (job.Started) retiring[job.Row.Id] = (job.Row.Lease!, job.Expires);
                Complete(job.Row, new("FAIL", "节点已撤销"), clock.GetUtcNow());
            }
        }
    }

    public MatrixResult? Tick(Func<MatrixItem, string?> localBlocker, string? stopping = null)
    {
        lock (gate)
        {
            if (fault != null) throw new IOException("无法持久化矩阵结果", fault);
            var now = clock.GetUtcNow();
            if (stopping == null) CheckRequiredRemote(now);
            if (PauseReason != null) stopping ??= "PAUSED";
            if (stopping != null)
            {
                closed = true;
                foreach (var job in active.Values)
                {
                    if (job.Started && job.Row.Lease!.Node != "local")
                        retiring[job.Row.Id] = (job.Row.Lease!, job.Expires);
                    log.Record(job.Row with { Ended = now, Status = "CANCELLED", Category = "CANCELLED", Detail = PauseReason ?? "控制器停止派发" });
                }
                active.Clear();
                return log.Publish(now, stopping, PauseReason);
            }
            Expire(now);
            if (PauseReason != null) return Tick(localBlocker, "PAUSED");
            // Do not declare a busy worker unavailable while it is executing other jobs.
            if (active.Count == 0 && retiring.Count == 0 && now >= discovery)
            {
                bool stalled = now - lastProgress >= TimeSpan.FromSeconds(settings.IdleSeconds);
                foreach (var (id, ready) in pending.ToArray())
                {
                    if (ready > now) continue;
                    var item = runtime.Items[id];
                    string? reason = localBlocker(item);
                    if (runtime.EnvironmentPack != null && MatrixRuntime.Prerequisites(item).FirstOrDefault(required =>
                        log.Last(required) is not { Status: "PASS", Unstable: false }) is { } prerequisite)
                    {
                        if (pending.ContainsKey(prerequisite) || active.ContainsKey(prerequisite)) continue;
                        reason = "专服前置未稳定通过 " + prerequisite;
                    }
                    if (remote && (now - lastProgress).TotalSeconds < settings.DiscoverySeconds) continue;
                    if (reason == null && !stalled) continue;
                    var prior = log.Last(id);
                    var detail = reason ?? "等待可用 CPU、内存、磁盘或图形槽超时";
                    if (remote) detail += "，等待期内无可接单节点" + (mismatch == null ? "" : $"（{mismatch}）");
                    // An unavailable retry must not downgrade a recorded failure to BLOCKED.
                    if (prior.Retry || prior.Status is "FAIL" or "TIMEOUT" or "PARTIAL")
                        log.Record(prior with { Retry = false, Detail = $"{prior.Detail}；未能重试，{detail}" });
                    else if (prior.Status != "BLOCKED" || prior.Detail != detail)
                        log.Record(new(id, "BLOCKED", prior.Attempts, Detail: detail, Ended: now, Lease: prior.Lease, Category: reason == null ? "RESOURCE_LIMIT" : "BLOCKED"));
                    pending.Remove(id);
                }
            }
            if (pending.Count == 0 && active.Count == 0)
            {
                closed = true;
                return log.Publish(now);
            }
            if (log.Dirty) log.Publish(now, "RUNNING");
            return null;
        }
    }
}
