using Runner.Core;
using Runner.Services.Compatibility;

namespace Runner.Services;

public sealed partial class RunnerHost
{
    public string[] ResourceRoots { get; set; } = [];
    public MatrixBudget Budget { get; set; } = new();
    private MatrixCoordinator? matrix;
    private readonly SemaphoreSlim matrixGate = new(1, 1);

    private MatrixRuntime? inventory;
    private NodeDiscovery? discovery;
    private readonly TaskCompletionSource<string[]> audited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void SetInventory(MatrixRuntime runtime) => inventory = runtime;
    public Task<string[]> AuditResult => audited.Task;
    public void SetDiscovery(MatrixRuntime runtime, bool offerUpdate = false)
    {
        if (server != null || inventory != null || matrix != null)
            throw new InvalidOperationException("节点盘点需要独立、未派发的控制器");
        discovery = new(runtime,offerUpdate);
    }

    public async Task<DiscoveryResult> DiscoverAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (server == null || discovery == null) throw new InvalidOperationException("尚未启用节点盘点");
        var devices = server.Devices;
        await discovery.WaitAsync(devices.Select(d => d.Id),timeout,ct);
        var result = discovery.Snapshot(devices,server.Transport);
        if (result.Online > 0) await Task.Delay(250,ct); // let the final SignalR acknowledgement drain
        return result;
    }

    public Dictionary<string,string[]> DiscoveryMissing() => discovery?.Missing() ?? [];

    private string? InventoryFile(string node, string sha) =>
        discovery?.Find(node,sha,server?.Transport.Authenticated.GetValueOrDefault(node) ?? 0)
        ?? inventory?.EnvironmentPack?.Find(sha,inventory.Items.Keys);
    private MatrixReply ExchangeMatrix(string node, MatrixRequest request)
    {
        if (publisher != null && request.Action == "catalog" && publisher.Matches(node))
            return new(BaselinePublisher.Action, Reason: publisherPin);
        if (discovery != null)
            return discovery.Exchange(node,request,server?.Transport.Authenticated.GetValueOrDefault(node) ?? 0);
        if (inventory?.EnvironmentPack is { } pack)
        {
            if (request.Action == "catalog")
                return new("catalog",Environment:new("audit",pack.Identity,inventory.Plan,ManagedEnvironment.AdapterHash,pack.Approval,true));
            if (request is {Action:"audit",Missing: { Length: <= 40000 } missing} && missing.All(Protocol.IsSha))
            {
                audited.TrySetResult(missing);
                return new("ack");
            }
            return new("wait");
        }
        return Volatile.Read(ref matrix)?.Exchange(node, request) ?? new("wait", Reason: "等待主节点启动兼容矩阵");
    }

    internal Task UploadMatrixAsync(MatrixLease lease, string hash, string path, CancellationToken ct) =>
        client.UploadAsync(lease.Challenge, MatrixArchive.Run(lease), hash, path, ct);

    public async Task RunManagedWorkerAsync(string trust, int parallel, bool once, CancellationToken ct, bool publisher = false, bool autoUpdate = false)
    {
        if (!client.IsPaired) throw new InvalidOperationException("需要本机配对");
        if (!Protocol.IsSha(trust)) throw new ArgumentException("需要独立核对的 catalog.json SHA-256");
        if (autoUpdate && !publisher) throw new ArgumentException("自动更新需要执行机固定发布者");
        string image = CompatPlan.Digest(Environment.ProcessPath!);
        bool installed = File.Exists(Path.Combine(DataDir,"agent.json"));
        string? attemptedUpdate = null;
        int updateAttempts = 0;
        ManagedEnvironment.RecoverPermissions(DataDir);
        ManagedEnvironment.ReleaseTemporaryMemory();
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown.Token);
        while (!life.IsCancellationRequested)
        {
            try
            {
                async Task<MatrixReply> Send(MatrixRequest request, CancellationToken token)
                {
                    var response = await client.ExchangeAsync(MatrixRequest.Prefix + Protocol.Encode(request), token);
                    return Protocol.Decode<MatrixReply>(response);
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var reply = await Send(new("catalog"), timeout.Token);
                if (reply.Action == BaselinePublisher.Action && publisher && reply.Reason == trust)
                {
                    // Return to the normal catalog exchange between sessions and after a disconnect.
                    await this.worker.RunAsync(new RemoteSource(client, trust), client.DeviceId, () => !Paused,
                        () => MemoryLimitMb, life.Token, once: true, returnOnIdle: true);
                    if (once) return;
                    await Task.Delay(1000, life.Token);
                    continue;
                }
                if (reply.Environment is { } offer)
                {
                    var source = new RemoteSource(client);
                    var pinned = trust;
                    bool diagnose = offer.Audit && reply.Reason == NodeDiscovery.ProtocolName;
                    DiscoverySignal? Signal(string phase) => diagnose
                        ? new(offer.Batch,phase,image,ManagedEnvironment.AdapterHash,publisher,autoUpdate,installed) : null;
                    async Task Report(string phase)
                    {
                        if (!diagnose) return;
                        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
                        deadline.CancelAfter(TimeSpan.FromSeconds(8));
                        var ack = await Send(new("diagnostic",Discovery:Signal(phase)),deadline.Token);
                        if (ack.Action != "ack") throw new InvalidDataException("主机未确认本轮盘点");
                    }
                    ManagedEnvironment pack;
                    string stage = "AUDIT_FAILED";
                    try
                    {
                        await Report("HELLO");
                        if (publisher)
                        {
                            stage = offer.Approval == null ? "SIGNATURE_MISSING" : "SIGNATURE_REJECTED";
                            var grant = CatalogTrust.Validate(offer.Approval ?? throw new InvalidDataException("缺少目录签名"),
                                trust,offer.Catalog.Sha256,offer.Adapter);
                            pinned = grant.Catalog;
                            if (grant.Update != null && autoUpdate)
                            {
                                stage = "UPDATE_FAILED";
                                if (CatalogTrust.UpdateBlocker(DataDir,grant,image,trust,autoUpdate) is { } reason)
                                    throw new InvalidDataException(stage = reason);
                                string identity = Protocol.Digest(grant);
                                if (attemptedUpdate != identity) { attemptedUpdate = identity; updateAttempts = 0; }
                                if (grant.Update.Sha256 != image)
                                {
                                    if (updateAttempts >= 2) throw new InvalidDataException("同一更新的自动尝试已用尽");
                                    await Report("UPDATING");
                                    updateAttempts++;
                                }
                                using var update = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
                                update.CancelAfter(TimeSpan.FromMinutes(5));
                                if (await CatalogTrust.UpgradeAsync(DataDir,offer.Approval,trust,offer.Catalog.Sha256,
                                    offer.Adapter,autoUpdate,source,update.Token)) return;
                            }
                        }
                        if (offer.Catalog.Sha256 != pinned) throw new InvalidDataException(stage = "CATALOG_MISMATCH");
                        if (diagnose && offer.Approval?.Grant.Update is { } proposed && proposed.Sha256 != image)
                            throw new InvalidDataException(stage = "UPDATE_NOT_AUTHORIZED");
                        if (offer.Adapter != ManagedEnvironment.AdapterHash)
                            throw new InvalidDataException(stage = "ADAPTER_MISMATCH");
                        stage = "AUDIT_FAILED";
                        timeout.CancelAfter(TimeSpan.FromSeconds(30));
                        pack = await ManagedEnvironment.ReceiveAsync(DataDir, offer, pinned, source, timeout.Token);
                        if (offer.Audit)
                        {
                            await Report("CHECKING_FILES");
                            using var audit = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
                            audit.CancelAfter(TimeSpan.FromMinutes(15));
                            var sampler = diagnose ? new CompatSampler(DataDir) : null;
                            string[] missing = await pack.AuditAsync(this,offer.Plan,audit.Token);
                            ManagedEnvironment.ReleaseTemporaryMemory();
                            MatrixPoll? poll = null;
                            if (sampler != null)
                            {
                                await Task.Delay(250,audit.Token);
                                var probe = new MatrixAgent(this,new MatrixRuntime(offer.Plan,pack),client.DeviceId,parallel,Send);
                                poll = probe.Poll(sampler.Read(),[]);
                            }
                            var replyAudit = await Send(new("audit",Poll:poll,Missing:missing,Discovery:Signal("COMPLETE")),audit.Token);
                            if (replyAudit.Action=="ack")
                            {
                                File.WriteAllText(Path.Combine(DataDir,"last-audit.json"),Protocol.Encode(new { offer.Catalog,missing }));
                                if (once) return;
                                await Task.Delay(5000,life.Token);
                            }
                            continue;
                        }
                    }
                    catch (Exception e) when (e is not OutOfMemoryException && diagnose && !life.IsCancellationRequested)
                    {
                        await Report(stage);
                        throw;
                    }
                    var runtime = new MatrixRuntime(offer.Plan, pack);
                    async Task<MatrixReply> Session(MatrixRequest request, CancellationToken token)
                    {
                        var answer = await Send(request, token);
                        if (request.Action == "poll" && answer.Action is "wait" or "stop")
                        {
                            var next = await Send(new("catalog"), token);
                            if (next.Environment?.Batch != offer.Batch) return new("refresh");
                        }
                        return answer;
                    }
                    var worker = new MatrixAgent(this, runtime, client.DeviceId, parallel, Session);
                    ManagedEnvironment.ReleaseTemporaryMemory();
                    try { await worker.RunAsync(life.Token, once); }
                    finally { ManagedEnvironment.ReleaseTemporaryMemory(); }
                    if (once) return;
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException && !life.IsCancellationRequested)
            {
                var error = Path.Combine(DataDir, "worker-error.txt");
                if (!File.Exists(error) || File.ReadAllText(error) != e.Message) File.WriteAllText(error, e.Message);
            }
            await Task.Delay(TimeSpan.FromSeconds(3), life.Token);
        }
    }

    public async Task RunMatrixWorkerAsync(MatrixRuntime runtime, int parallel, bool once, CancellationToken ct)
    {
        if (parallel is < 1 or > 256) throw new ArgumentException("节点并行上限为 1–256");
        if (!client.IsPaired) throw new InvalidOperationException("请先完成配对");
        if (remoteLoop != null) throw new InvalidOperationException("普通 Worker 已启动");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown.Token);
        async Task<MatrixReply> Send(MatrixRequest request, CancellationToken token)
        {
            var reply = await client.ExchangeAsync(MatrixRequest.Prefix + Protocol.Encode(request), token);
            return Protocol.Decode<MatrixReply>(reply);
        }
        var worker = new MatrixAgent(this, runtime, client.DeviceId, parallel, Send);
        try { await worker.RunAsync(lifetime.Token, once); }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
    }

    public async Task<MatrixResult> RunMatrixAsync(MatrixRuntime runtime, MatrixSettings settings,
        string? resume, bool retryFailed, CancellationToken ct, TimeSpan? timeout = null,
        IProgress<string>? progress = null, Func<string?>? control = null)
    {
        if (discovery != null) throw new InvalidOperationException("节点盘点期间禁止派发");
        if (!LocalEnabled && server == null) throw new InvalidOperationException("关闭本机执行时需要 --listen");
        if (!await matrixGate.WaitAsync(0, ct)) throw new InvalidOperationException("已有矩阵正在执行");
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown.Token);
            if (timeout != null) lifetime.CancelAfter(timeout.Value);
            if (runtime.EnvironmentPack != null) ManagedEnvironment.RecoverPermissions(DataDir);
            var coordinator = new MatrixCoordinator(DataDir, runtime, settings, server != null, resume, retryFailed);
            string message = $"Matrix {coordinator.Batch}  {MatrixJournal.Folder(DataDir, coordinator.Batch)}";
            if (progress != null) progress.Report(message);
            else Console.Error.WriteLine(message);
            Volatile.Write(ref matrix, coordinator);
            var agent = LocalEnabled ? new MatrixAgent(this, runtime, "local", settings.MaxParallel,
                (request, _) => Task.FromResult(coordinator.Exchange("local", request))) : null;
            string? Blocked(MatrixItem item) => agent == null ? "仅允许远端运行" : agent.Blocker(item);
            var localRun = agent?.RunAsync(lifetime.Token);
            try
            {
                while (true)
                {
                    string? stop = ct.IsCancellationRequested || shutdown.IsCancellationRequested ? "CANCELLED" :
                        lifetime.IsCancellationRequested ? "TIMEOUT" : null;
                    stop ??= control?.Invoke();
                    if (coordinator.Tick(Blocked, stop) is { } finished)
                    {
                        // Keep the listener alive for the next heartbeat so connected
                        // workers can stop immediately and acknowledge process cleanup.
                        await lifetime.CancelAsync();
                        if (localRun != null) await IgnoreCancellation(localRun);
                        for (int i = 0; i < 610 && server != null && coordinator.AwaitingCleanup; ++i)
                            await Task.Delay(100);
                        return finished;
                    }
                    if (localRun is { IsCompleted: true }) await localRun;
                    try { await Task.Delay(400, lifetime.Token); }
                    catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                }
            }
            finally
            {
                Volatile.Write(ref matrix, null);
                await lifetime.CancelAsync();
                if (localRun != null) await IgnoreCancellation(localRun);
            }
        }
        finally { matrixGate.Release(); }
    }
}
