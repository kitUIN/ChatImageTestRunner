using System.Diagnostics;
using System.Text.Json;

namespace Runner.Services.Compatibility;

public sealed record CompatProgress(CompatSummary Summary, int Limit, CompatCapacity Resources);

public static class CompatBatch
{
    public static async Task<(CompatCapacity Resources, int Limit)> PreviewAsync(string dataDir, int maximum, CancellationToken ct)
    {
        var sampler = new CompatSampler(dataDir);
        await Task.Delay(750, ct);
        var resources = sampler.Read();
        return (resources, resources.Limit(maximum));
    }

    public static async Task<CompatSummary> RunAsync(RunnerHost host, CompatPlan plan, int maximum, TimeSpan window,
        string? resume, bool retryFailed, CancellationToken ct, IProgress<CompatProgress>? progress = null)
    {
        bool Consent() => host.LocalEnabled && host.AllowServer && host.EulaAccepted;
        if (!Consent()) throw new UnauthorizedAccessException("需要 --allow-server 和本机有效的专服授权");
        var sampler = new CompatSampler(host.DataDir);
        await Task.Delay(750, ct);
        return await ScheduleAsync(host.DataDir, plan, maximum, window, resume, retryFailed, sampler.Read,
            (item, created, token) => item.Probe!.RunAsync(host.DataDir, Consent, token, created, item.InstallationHash),
            TimeSpan.FromSeconds(3), ct, progress, Consent);
    }

    internal static async Task<CompatSummary> ScheduleAsync(string dataDir, CompatPlan plan, int maximum, TimeSpan window,
        string? resume, bool retryFailed, Func<CompatCapacity> sample,
        Func<CompatItem, Action<string>, CancellationToken, Task<string>> execute, TimeSpan interval, CancellationToken ct,
        IProgress<CompatProgress>? progress = null, Func<bool>? canStart = null)
    {
        if (maximum <= 0 || window <= TimeSpan.Zero || retryFailed && resume == null)
            throw new ArgumentException("需要正数并行上限和运行窗口，重试需指定原批次");
        var log = new CompatJournal(dataDir, plan, resume);
        var current = log.Publish();
        Console.Error.WriteLine($"兼容批次 {log.Batch}，{current.ReportPath}");
        bool Pending(CompatItem item) => item.Runnable && log.Last(item.Id).Status switch
        {
            "NOT_RUN" or "CANCELLED" => true,
            "FAIL" or "PARTIAL" or "BLOCKED" => retryFailed,
            _ => false
        };
        var pending = new Queue<CompatItem>(plan.Items.Where(Pending));
        var running = new List<Task<CompatAttempt>>();
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var clock = Stopwatch.StartNew();
        string? stopReason = null;
        int lastLimit = -1;
        try
        {
            while (pending.Count + running.Count > 0)
            {
                foreach (var done in running.Where(x => x.IsCompleted).ToArray())
                {
                    var result = await done;
                    running.Remove(done);
                    log.Record(result);
                    Console.Error.WriteLine($"{result.Id} {result.Status} {result.Detail}");
                    current = log.Publish();
                }
                if (ct.IsCancellationRequested) stopReason = "用户取消，已停止派发并清理本轮进程。";
                else if (canStart?.Invoke() == false) stopReason = "本机专服授权已撤销，已停止派发。";
                else if (pending.Count > 0 && clock.Elapsed >= window) stopReason = "派发窗口结束，待测项可续跑。";
                if (running.Count == 0 && (stopReason != null || pending.Count == 0)) break;
                var capacity = sample();
                int limit = stopReason == null ? capacity.Limit(maximum) : 0;
                if (limit != lastLimit)
                {
                    Console.Error.WriteLine($"并行上限 {limit}，CPU {capacity.CpuPercent:F1}%，可用内存 {capacity.FreeMb} MiB，磁盘 {capacity.DiskMb} MiB");
                    lastLimit = limit;
                }
                // Stagger JVM launches. A falling limit only pauses admission.
                if (running.Count < limit && pending.TryDequeue(out var item))
                {
                    var start = new CompatAttempt(item.Id, log.Last(item.Id).Attempt + 1, "RUNNING", DateTimeOffset.Now);
                    log.Record(start);
                    running.Add(Task.Run(() => AttemptAsync(item, start, execute, shutdown.Token)));
                    Console.Error.WriteLine($"{item.Id} RUNNING {item.Scope}");
                    current = log.Publish();
                }
                log.Sample(capacity, limit, running.Count, pending.Count);
                progress?.Report(new(current, limit, capacity));
                if (stopReason != null)
                    await Task.WhenAny(running);
                else
                {
                    try { await Task.Delay(interval, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                }
            }
            return log.Publish(stopReason);
        }
        finally
        {
            // A failed sampler or full report volume must not leave unobserved JVMs running.
            shutdown.Cancel();
            await Task.WhenAll(running);
        }
    }

    private static async Task<CompatAttempt> AttemptAsync(CompatItem item, CompatAttempt start,
        Func<CompatItem, Action<string>, CancellationToken, Task<string>> execute, CancellationToken ct)
    {
        string? path = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            path = await execute(item, created => path = created, ct);
            var bytes = await File.ReadAllBytesAsync(path, CancellationToken.None);
            using var doc = JsonDocument.Parse(bytes);
            string? state = doc.RootElement.GetProperty("status").GetString();
            if (state is not ("PASS" or "PARTIAL")) throw new InvalidDataException("没有可验收的专服收据");
            string check = item.Probe?.Addon?.Name switch
            {
                "No Chat Reports" => "No Chat Reports 加载及 preventsChatReports=true",
                "Styled Chat" => "Styled Chat 加载和重载响应",
                "Fuji" => "Fuji chat.style 启用",
                _ when item.Kind == "plugin" => "V2 收发频道各注册一次，停服后清零",
                _ when item.Kind == "hybrid" => "双装时 Bukkit 插件自动停用",
                _ => "ChatImage 类来源与世界标记"
            };
            string detail = state == "PASS" ? $"两轮同世界验证通过，已确认 {check}" : $"两轮复启通过，未确认 {check}";
            if (state == "PARTIAL" && item.Probe?.Addon?.Name == "No Chat Reports")
            {
                var gaps = doc.RootElement.GetProperty("launches").EnumerateArray()
                    .Where(x => !x.GetProperty("signal").GetBoolean())
                    .Select(x => $"第 {x.GetProperty("round")} 轮" +
                        (!x.GetProperty("addonLoaded").GetBoolean() ? "缺少加载记录" :
                            x.GetProperty("preventsChatReports").ValueKind == JsonValueKind.Null
                                ? "未返回有效的 preventsChatReports 字段" : "返回 preventsChatReports=false"));
                detail = "两轮复启通过，" + string.Join("，", gaps);
            }
            return start with { Status = state, Ended = DateTimeOffset.Now, Detail = detail, Evidence = path,
                EvidenceHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) };
        }
        catch (Exception ex)
        {
            string status = ct.IsCancellationRequested ? "CANCELLED" :
                ex.GetBaseException() is UnauthorizedAccessException ? "BLOCKED" : "FAIL";
            return start with { Status = status, Ended = DateTimeOffset.Now, Evidence = File.Exists(path) ? path : null,
                Detail = status == "CANCELLED" ? "已取消" : ex.Message };
        }
    }
}
