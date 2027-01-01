using System.Collections.Concurrent;
using Runner.Build;
using Runner.Controller;
using Runner.Core;
using Runner.Minecraft;
using Runner.Network;
using Runner.Storage;
using Runner.Worker;
using Runner.Reporting;

namespace Runner.Services;

public sealed record DeviceView(string Id, string Name, string Status);

public sealed partial class RunnerHost : IAsyncDisposable
{
    public static string DefaultDirectory => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "ChatImageTestRunner");
    private readonly CancellationTokenSource shutdown = new();
    private readonly JobStore store;
    private readonly BootQueue queue;
    private readonly BootExecutor executor;
    private readonly WorkerAgent local, worker;
    private readonly NodeClient client;
    private readonly ConcurrentDictionary<string, JobView> remoteHistory = [];
    private readonly ConcurrentDictionary<string, CancellationTokenSource> preparations = [];
    private readonly ConcurrentBag<Task> background = [];
    private readonly SemaphoreSlim build = new(1);
    private NodeServer? server;
    private readonly string? identityDir;
    private CancellationTokenSource? remoteLifetime;
    private Task? remoteLoop;
    private volatile bool localEnabled = true;
    private volatile bool paused;
    private volatile int memoryLimit = 4096;

    private int resumed;
    public RunnerHost(string? dataDir = null, bool localEnabled = true, bool deferController = false, bool loadHistory = true, string? identityDir = null)
    {
        this.identityDir = identityDir;
        this.localEnabled = localEnabled;
        DataDir = Path.GetFullPath(dataDir ?? DefaultDirectory);
        store = new JobStore(DataDir);
        queue = new BootQueue(DataDir, store, loadHistory: loadHistory);
        executor = new BootExecutor(DataDir)
        {
            AllowClient = () => AllowClient, AllowServer = () => AllowServer,
            AllowNetwork = () => AllowNetwork, HasConsent = () => EulaAccepted
        };
        client = new NodeClient(!localEnabled && identityDir != null && File.Exists(Path.Combine(identityDir,"network","worker.bin")) ? identityDir : DataDir);
        local = new WorkerAgent(DataDir, executor, store.Log);
        worker = new WorkerAgent(DataDir, executor, store.Log, UpdateWorkerHistory);
        if (loadHistory)
            foreach (var job in JobStore.Read(DataDir).Where(j => j.Project == ""))
                remoteHistory[job.View.Id] = job.View;
        if (!deferController) ResumeController();
    }

    public void ResumeController()
    {
        if (Interlocked.Exchange(ref resumed, 1) != 0) return;
        foreach (var group in queue.Pending.GroupBy(j => j.View.BatchId == "" ? j.View.Id : j.View.BatchId))
            Prepare(group.ToArray());
        background.Add(Task.Run(() => local.RunAsync(new LocalSource(queue), "local",
            () => LocalEnabled, () => MemoryLimitMb, shutdown.Token)));
        background.Add(Task.Run(TickAsync));
    }

    public string DataDir { get; }
    public bool LocalEnabled { get => localEnabled; set => localEnabled = value; }
    public bool Paused { get => paused; set => paused = value; }
    public int MemoryLimitMb { get => memoryLimit; set => memoryLimit = Math.Clamp(value, 1024, 65536); }
    public string Address => server?.Address ?? "";
    public string PublicKeyPin => server?.PublicKeyPin ?? "";
    public string Fingerprint => server?.Fingerprint ?? "";
    public bool IsPaired => client.IsPaired;
    public string PairedAddress => client.Address;
    public string WorkerStatus => worker.Status;
    public long CacheBytes => executor.CacheBytes;
    public string EnvironmentSummary
    {
        get
        {
            var c = executor.Inspect(true, MemoryLimitMb);
            return $"{(c.WindowsX64 ? "Windows x64" : "不支持此系统")}  ·  {c.FreeMb} MB 可用内存  ·  " +
                $"{c.DiskMb / 1024.0:F1} GiB 剩余空间  ·  {(c.Graphics ? "图形会话可用" : "无图形会话")}  ·  Java 17 按需准备";
        }
    }

    public IReadOnlyList<JobView> Jobs => remoteLoop == null ? queue.History
        : remoteHistory.Values.OrderByDescending(j => j.EvidencePath).ToArray();
    internal Job[] BatchJobs(string id) => queue.Snapshot.Where(j => j.View.BatchId == id).ToArray();
    public IReadOnlyList<DeviceView> Devices => server?.Devices
        .Select(d => new DeviceView(d.Id, d.Name, Volatile.Read(ref matrix)?.NodeStatus(d.Id) ?? queue.NodeStatus(d.Id))).ToArray() ?? [];
    public IReadOnlyList<string> Logs => store.Logs;

    public Task<string> QueueBootAsync(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot) || !Directory.Exists(projectRoot))
            throw new DirectoryNotFoundException("请选择包含 ChatImage-jar 的 ChatImage 项目根目录");
        var job = queue.Enqueue(projectRoot);
        Prepare(job);
        return Task.FromResult(job.View.Id);
    }

    public void Cancel(string jobId)
    {
        queue.Cancel(jobId);
        if (preparations.TryGetValue(jobId, out var cts) &&
            !queue.Pending.Any(j => preparations.GetValueOrDefault(j.View.Id) == cts))
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task TickAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(shutdown.Token))
        {
            queue.Tick(LocalEnabled);
            CheckLocalAdmission();
        }
    }

    private void Prepare(params Job[] group)
    {
        Job job = group[0];
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        foreach (var item in group) preparations[item.View.Id] = cancel;
        background.Add(Task.Run(async () =>
        {
            try
            {
                await build.WaitAsync(cancel.Token);
                try
                {
                    void Update(string s)
                    {
                        foreach (var item in group) queue.Progress(item.View.Id, s);
                    }
                    var progress = new InlineProgress(Update);
                    var files = job.BuildFromSource ?
                        await ForgeBuild.BuildAsync(job.Project, DataDir, progress, cancel.Token) :
                        await ForgeBuild.PrepareAsync(job.Project, DataDir, progress, cancel.Token);
                    Update("核验 Java 17 和 Forge 运行环境");
                    var sources = new Dictionary<string, string>(ForgeRuntime.LocateSources(job.Project))
                    {
                        [files.ReleaseSha256] = files.ReleasePath,
                        [files.DriverSha256] = files.DriverPath
                    };
                    if (group.Any(item => item.View.Cases[0] is 'S' or 'N' or 'R'))
                        foreach (var pair in ServerRuntime.LocateSources(job.Project)) sources[pair.Key] = pair.Value;
                    foreach (var item in group)
                    {
                        cancel.Token.ThrowIfCancellationRequested();
                        try { PrepareSession(item, files, sources); }
                        catch (Exception e) { queue.Block(item.View.Id, $"准备失败，{e.Message}"); }
                    }
                }
                finally { build.Release(); }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception ex)
            {
                foreach (var item in group) queue.Block(item.View.Id, $"准备失败，{ex.Message}");
            }
            finally
            {
                foreach (var item in group) preparations.TryRemove(item.View.Id, out _);
                cancel.Dispose();
            }
        }));
    }

    public async Task ListenAsync(string url, System.Net.IPAddress? installPeer = null)
    {
        if (server != null) throw new InvalidOperationException("远程接入已启用");
        var candidate = new NodeServer(DataDir, new NodeHandler(queue, ExchangeMatrix, () => Volatile.Read(ref matrix), InventoryFile, publisher), identityDir: identityDir);
        try
        {
            if (installPeer != null)
            {
                var path = Environment.ProcessPath!;
                OfflineUpdate.ValidateCli(path);
                candidate.OfferInstaller(installPeer,path,Compatibility.CompatPlan.Digest(path));
            }
            await candidate.StartAsync(url, shutdown.Token);
            server = candidate;
            store.Log("已启用远程接入");
        }
        catch
        {
            await candidate.DisposeAsync();
            throw;
        }
    }

    public async Task StopListeningAsync()
    {
        var old = Interlocked.Exchange(ref server, null);
        if (old == null) return;
        await old.DisposeAsync();
        store.Log("已关闭远程接入");
    }

    public string CreatePairingCode() => server?.CreatePairingCode() ?? throw new InvalidOperationException("请先启用远程接入");

    public void Revoke(string deviceId)
    {
        if (server == null) throw new InvalidOperationException("请先启用远程接入");
        server.Revoke(deviceId);
        Volatile.Read(ref matrix)?.Revoke(deviceId);
        queue.Revoke(deviceId);
        store.Log("已撤销设备");
    }

    public async Task PairAsync(string address, string fingerprint, string code, string name)
    {
        if (worker.Busy) throw new InvalidOperationException("更换主节点前请先停止当前任务");
        if (remoteLifetime != null)
        {
            await remoteLifetime.CancelAsync();
            await IgnoreCancellation(remoteLoop!);
            remoteLifetime.Dispose();
            remoteLifetime = null;
            remoteLoop = null;
        }
        await client.PairAsync(address, fingerprint, code, name, shutdown.Token);
        store.Log("配对成功");
    }

    public void StartWorker(bool once = false)
    {
        if (!client.IsPaired) throw new InvalidOperationException("请先完成配对");
        if (remoteLoop != null) return;
        LocalEnabled = false;
        remoteLifetime = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        var token = remoteLifetime.Token;
        remoteLoop = Task.Run(() => worker.RunAsync(new RemoteSource(client), client.DeviceId,
            () => !Paused, () => MemoryLimitMb, token, once));
    }

    private void UpdateWorkerHistory(Assignment task, string state, string step)
    {
        var path = Path.Combine(DataDir, "instances", task.RunId);
        var view = new JobView(task.JobId, state, step, task.Node, "", path, string.Join(',', task.Plan.Cases),
            task.Plan.BatchId ?? "", task.Attempt);
        remoteHistory[task.JobId] = view;
        store.Write(new Job("", view, task.Attempt, task));
    }

    public void StopCurrent() => worker.Stop();
    public Task ClearCacheAsync() => executor.ClearAsync();

    private static async Task IgnoreCancellation(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (shutdown.IsCancellationRequested) return;
        await shutdown.CancelAsync();
        await StopListeningAsync();
        if (remoteLoop != null) await IgnoreCancellation(remoteLoop);
        await IgnoreCancellation(Task.WhenAll(background));
        await client.DisposeAsync();
        store.Dispose();
        remoteLifetime?.Dispose();
        build.Dispose();
        shutdown.Dispose();
    }
}
