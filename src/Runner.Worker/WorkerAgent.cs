using Runner.Core;
using Runner.Minecraft;
using System.Diagnostics;

namespace Runner.Worker;

// One complete session at a time. Both local and network workers acknowledge the lease
// before starting, and confirm cleanup only after the executor has stopped Java.
public sealed class WorkerAgent(string dataDir, BootExecutor executor, Action<string> log,
    Action<Assignment, string, string>? changed = null)
{
    private volatile CancellationTokenSource? current;
    private volatile string status = "未连接";
    public string Status => status;
    public bool Busy => current != null;
    public void Stop()
    {
        try { current?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public async Task RunAsync(IWorkSource source, string node, Func<bool> allow, Func<int> memoryLimit,
        CancellationToken ct, bool once = false, bool returnOnIdle = false)
    {
        string pending = Path.Combine(dataDir, $"return-{node}.json");
        string active = Path.Combine(dataDir, $"active-{node}.json");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (File.Exists(active) && !File.Exists(pending))
                {
                    // A process crash bypasses the normal finally blocks. Do not claim
                    // another session or acknowledge cleanup while its JVM can still run.
                    var previous = Protocol.Decode<Assignment>(await File.ReadAllTextAsync(active, ct));
                    previous.Validate(node, ForgeRuntime.LockSha256);
                    if (!RuntimeIdle())
                    {
                        status = "等待中断会话的 Java 进程退出";
                        await Task.Delay(3000, ct);
                        continue;
                    }
                    await StageAsync(new("cleaned", Task: previous));
                }
                if (File.Exists(pending))
                {
                    var request = Protocol.Decode<Request>(await File.ReadAllTextAsync(pending, ct));
                    await DeliverAsync(request);
                    if (once && request.Action == "finish") return;
                }
                bool enabled = allow();
                var capacity = executor.Inspect(enabled, memoryLimit());
                var poll = await source.ExchangeAsync(new("poll", capacity), ct);
                if (poll is { Action: "offer", Task: { } task } && enabled && allow())
                {
                    task.Validate(node, ForgeRuntime.LockSha256);
                    if (capacity.Missing(task.Plan) is { } reason)
                        throw new InvalidOperationException(reason);
                    await RunSessionAsync(task);
                    if (once) return;
                    continue;
                }
                status = !enabled ? "已暂停接单" : poll.Reason ?? "已连接，等待任务";
                if (returnOnIdle) return;
                await Task.Delay(1200, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (returnOnIdle) throw;
                var message = $"连接或传输异常，正在重试（{ex.GetType().Name}）";
                if (status != message) log(message);
                status = message;
                await Task.Delay(3000, ct);
            }
        }

        async Task DeliverAsync(Request request)
        {
            if (request.Task == null || request.Task.Node != node || request.Action is not ("cleaned" or "finish"))
                throw new InvalidDataException("本地待回传记录无效");
            request.Task.Validate(node, ForgeRuntime.LockSha256);
            if (request.Result?.Bundle is { } file)
            {
                string zip = ProofBundle.Package(Path.Combine(dataDir, "instances", request.Task.RunId));
                var renewal = await source.ExchangeAsync(new("heartbeat", Task: request.Task, Step: "evidence"), ct);
                if (renewal.Action == "continue")
                {
                    using var transfer = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var upload = source.UploadAsync(request.Task, file, zip, transfer.Token);
                    try
                    {
                        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
                        while (!upload.IsCompleted)
                        {
                            var tick = timer.WaitForNextTickAsync(transfer.Token).AsTask();
                            if (await Task.WhenAny(upload, tick) == upload) break;
                            if (!await tick) break;
                            var heartbeat = await source.ExchangeAsync(new("heartbeat", Task: request.Task, Step: "evidence"), ct);
                            if (heartbeat.Action != "continue") break;
                        }
                    }
                    finally
                    {
                        await transfer.CancelAsync();
                        try { await upload; }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                    }
                }
            }
            var response = await source.ExchangeAsync(request, ct);
            if (response.Action == "stop" && request.Action == "finish")
                await source.ExchangeAsync(new("cleaned", Task: request.Task), ct);
            if (response.Action is not ("ack" or "stop")) throw new InvalidDataException("主节点未确认接收");
            string state = response.Reason is "PASS" or "FAIL" or "CANCELLED" or "BLOCKED" ? response.Reason : "CANCELLED";
            changed?.Invoke(request.Task, state, response.Action == "ack" ? "主节点已确认回传" : "租约已失效");
            File.Delete(active);
            File.Delete(pending);
        }

        async Task StageAsync(Request request)
        {
            await File.WriteAllTextAsync(pending + ".tmp", Protocol.Encode(request), CancellationToken.None);
            File.Move(pending + ".tmp", pending, true);
        }

        async Task RunSessionAsync(Assignment task)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var monitoring = CancellationTokenSource.CreateLinkedTokenSource(ct);
            current = stop;
            string phase = "prepare";
            string? substep = null;
            bool lost = false;
            Task? monitor = null;
            try
            {
                await File.WriteAllTextAsync(active + ".tmp", Protocol.Encode(task), ct);
                File.Move(active + ".tmp", active, true);
                Reply accepted;
                try { accepted = await source.ExchangeAsync(new("start", Task: task), ct); }
                catch
                {
                    // A lost start acknowledgement may have committed the lease.
                    // No child exists at this point, so the owner can safely release it.
                    await StageAsync(new("cleaned", Task: task));
                    throw;
                }
                if (accepted.Action != "continue")
                {
                    File.Delete(active);
                    return;
                }

                async Task HeartbeatAsync()
                {
                    var last = DateTimeOffset.UtcNow;
                    while (!monitoring.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(2000, monitoring.Token);
                            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(monitoring.Token);
                            timeout.CancelAfter(TimeSpan.FromSeconds(8));
                            var reply = await source.ExchangeAsync(new("heartbeat", Task: task,
                                Step: Volatile.Read(ref substep) ?? Volatile.Read(ref phase)), timeout.Token);
                            if (reply.Action != "continue") break;
                            last = DateTimeOffset.UtcNow;
                        }
                        catch (Exception) when (monitoring.IsCancellationRequested) { return; }
                        catch (Exception)
                        {
                            if ((DateTimeOffset.UtcNow - last).TotalSeconds > Protocol.LeaseSeconds - 15) break;
                        }
                    }
                    if (monitoring.IsCancellationRequested) return;
                    lost = true;
                    await stop.CancelAsync();
                }

                void Progress(string step)
                {
                    Volatile.Write(ref phase, step.StartsWith("采集") ? "evidence" :
                        step.StartsWith("启动") || phase == "launch" ? "launch" : "transfer");
                    // Only transmit a fixed progress code, never a path or arbitrary log line.
                    Volatile.Write(ref substep, step switch
                    {
                        _ when step.StartsWith("重启同一专服") => "restart",
                        _ when step.Contains("等待玩家 A") => "player-a",
                        _ when step.Contains("等待玩家 B") => "player-b",
                        _ when step.StartsWith("N01 核对") => "roster",
                        _ when step.StartsWith("N02 第") => "forward",
                        _ when step.StartsWith("N05 第") => "reverse",
                        _ when step.StartsWith("N06 第") => "offline",
                        _ when step.StartsWith("R01 第") => "reconnect",
                        _ => null
                    });
                    status = step;
                    log(step);
                    changed?.Invoke(task, "RUNNING", step);
                }

                monitor = HeartbeatAsync();
                BootResult result;
                try
                {
                    result = await executor.ExecuteAsync(task, node, memoryLimit, source, Progress, stop.Token);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    result = BootResult.Create(task, -1, "", [], "cancelled");
                }
                catch (Exception e)
                {
                    log($"执行异常 {e.Message}");
                    result = BootResult.Create(task, -1, "", [], e is TimeoutException ? "timeout"
                        : phase == "transfer" || phase == "prepare" ? "prepare" : "launch");
                }
                await monitoring.CancelAsync();
                await monitor;
                // Only retry after the entire owned process tree has exited.
                var request = lost || ct.IsCancellationRequested
                    ? new Request("cleaned", Task: task)
                    : new Request("finish", Task: task, Result: result);
                await StageAsync(request);
                if (!ct.IsCancellationRequested) await DeliverAsync(request);
            }
            finally
            {
                await monitoring.CancelAsync();
                if (monitor != null) await monitor;
                current = null;
            }
        }
    }

    private bool RuntimeIdle()
    {
        string exe = BootExecutor.JavaPath(dataDir);
        var processes = Process.GetProcessesByName("java");
        try
        {
            foreach (var process in processes)
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) return false;
                }
                catch (InvalidOperationException) when (process.HasExited) { }
                catch (System.ComponentModel.Win32Exception) { return false; }
            }
            return true;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }
}
