using System.Text.Json;
using Runner.Controller;
using Runner.Reporting;
using Runner.Services.Compatibility;

namespace Runner.Services.Suites;

public sealed partial class SuiteRun
{
    public Task<SuiteResult> RunAsync(RunnerHost host, CancellationToken ct,
        IProgress<string>? progress = null, TimeSpan? timeout = null) =>
        RunCoreAsync(host, ct, progress, timeout, null);

    // The detached controller publishes only after shutdown and evidence replay.
    public Task<SuiteResult> RunStagedAsync(RunnerHost host, string runId, CancellationToken ct, TimeSpan timeout) =>
        RunCoreAsync(host, ct, null, timeout, runId);

    private async Task<SuiteResult> RunCoreAsync(RunnerHost host, CancellationToken ct,
        IProgress<string>? progress, TimeSpan? timeout, string? stagedId)
    {
        if (HasChecks && !Directory.Exists(inputs.Project))
            throw new DirectoryNotFoundException("游戏回归需要指定有效的 ChatImage 工程目录 --project");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } duration) stop.CancelAfter(duration);
        var started = DateTimeOffset.UtcNow;
        var runId = stagedId ?? Guid.NewGuid().ToString("N");
        var folder = stagedId == null ? Stage(host.DataDir, runId) : SuiteResult.Folder(host.DataDir, runId);
        var resultPath = Path.Combine(folder, "result.json");
        progress?.Report($"Suite {runId}  {resultPath}");

        if (HasChecks) host.ResumeController();
        var results = new List<SuiteTaskResult>();
        for (int i = 0; i < Tasks.Count;)
        {
            // Queue adjacent game batches together for the controller's worker pool.
            // Finish the group before starting a separate local compatibility scheduler.
            if (Tasks[i].Kind == "check")
            {
                int first = i;
                while (i < Tasks.Count && Tasks[i].Kind == "check") i++;
                results.AddRange(await Task.WhenAll(Tasks.Skip(first).Take(i - first).Select(ExecuteAsync)));
            }
            else results.Add(await ExecuteAsync(Tasks[i++]));
        }

        string status = ct.IsCancellationRequested ? "CANCELLED" : stop.IsCancellationRequested ? "TIMEOUT" :
            results.All(t => t.Status == "NO_CHANGES") ? "NO_CHANGES" :
            results.All(t => t.Status is "PASS" or "NO_CHANGES") ? "PASS" :
            results.Any(t => t.Status == "FAIL") ? "FAIL" :
            results.First(t => t.Status is not ("PASS" or "NO_CHANGES")).Status;
        int exit = ct.IsCancellationRequested ? 130 : status is "PASS" or "NO_CHANGES" ? 0 : 1;
        var result = new SuiteResult(1, Name, runId, PlanSha256, started, DateTimeOffset.UtcNow,
            status, exit, resultPath, results.ToArray());
        if (stagedId == null) result.Publish();
        return result;

        async Task<SuiteTaskResult> ExecuteAsync(SuitePreview task)
        {
            if (stop.IsCancellationRequested) return Skipped(task, "NOT_RUN", "已停止派发");
            progress?.Report($"{task.Id}  {task.Kind}  {task.Items.Length}");
            SuiteTaskResult completed;
            try
            {
                completed = task.Kind switch
                {
                    "check" when task.Check!.NoChanges => new(task.Id, task.Kind, "NO_CHANGES", []),
                    "check" => await CheckAsync(host, task, stop.Token, progress),
                    "compat" => await CompatAsync(host, task, stop.Token),
                    "matrix" => await MatrixAsync(host, task, progress, stop.Token),
                    "inspect" => Inspect(task, stop.Token),
                    _ => throw new InvalidOperationException(task.Kind)
                };
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                completed = Skipped(task, "CANCELLED", "已取消");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // An unavailable adapter or a failed report must not hide later tasks.
                completed = Skipped(task, "BLOCKED", ex.Message);
            }
            progress?.Report($"{task.Id}  {completed.Status}");
            return completed;
        }
    }

    private static SuiteTaskResult Skipped(SuitePreview task, string status, string detail) =>
        new(task.Id, task.Kind, status, task.Items.Select(id => new SuiteItemResult(id, status, detail)).ToArray(), detail);

    private SuiteTaskResult Inspect(SuitePreview task, CancellationToken ct)
    {
        var items = new List<SuiteItemResult>();
        foreach (var target in task.Items)
        {
            if (ct.IsCancellationRequested)
            {
                items.Add(new(target, "NOT_RUN", "已停止派发"));
                continue;
            }
            var report = catalog!.Check(target);
            items.Add(report.Results.FirstOrDefault() is { } release
                ? new(target, "PASS", release.Packaging, 1, ReleaseSha256: release.Sha256, Node: "local")
                : new(target, "FAIL", report.Errors.Single().Error, 1, Node: "local"));
        }
        string status = items.Any(i => i.Status == "NOT_RUN") ? "CANCELLED" :
            items.All(i => i.Status == "PASS") ? "PASS" : "FAIL";
        return new(task.Id, task.Kind, status, items.ToArray());
    }

    private async Task<SuiteTaskResult> CheckAsync(RunnerHost host, SuitePreview task, CancellationToken ct,
        IProgress<string>? progress)
    {
        var batchId = await host.QueuePlanAsync(inputs.Project!, task.Check!, inputs.Build);
        progress?.Report($"{task.Id}  Batch {batchId}");
        BatchView batch;
        while (true)
        {
            if (ct.IsCancellationRequested) host.CancelBatch(batchId);
            batch = host.Batches.Single(b => b.Id == batchId);
            if (batch.Finished) break;
            await Task.Delay(500);
        }

        var jobs = host.BatchJobs(batchId);
        var summary = Reports.Summarize(task.Check!, jobs.SelectMany(j => j.Outcomes ?? [])
            .Select(BootQueue.ToObservation).ToArray());
        var byCase = jobs.SelectMany(j => j.View.Cases.Split(',').Select(id => (id, j))).ToDictionary(p => p.id, p => p.j);
        var items = summary.Cases.Select(row =>
        {
            var job = byCase.GetValueOrDefault(row.Case);
            var view = job?.View;
            string detail = row.Status is "FAIL" or "BLOCKED" && view?.Status == row.Status && !row.Unstable
                ? view.Step : row.Detail;
            return new SuiteItemResult(row.Case, row.Status, detail, row.Attempts, row.Unstable, view?.Id,
                view?.EvidencePath is { Length: > 0 } path ? path : null, job?.Plan?.Release.Sha256,
                string.IsNullOrEmpty(view?.Node) ? null : summary.Results.LastOrDefault(r => r.Case == row.Case)?.Node,
                task.Check!.Entries.Single(c => c.Case == row.Case).Title);
        }).ToArray();
        return new(task.Id, task.Kind, batch.Status, items,
            summary.Errors.Length == 0 ? batch.Summary : string.Join(" ", summary.Errors),
            batchId, Path.ChangeExtension(batch.ReportPath, ".json"));
    }

    private async Task<SuiteTaskResult> MatrixAsync(RunnerHost host, SuitePreview task, IProgress<string>? progress, CancellationToken ct)
    {
        var runtime = task.Matrix!;
        var result = await host.RunMatrixAsync(runtime, inputs.Settings ?? new(inputs.MaxParallel), null, false, ct, progress: progress);
        string folder = Path.GetDirectoryName(result.ReportPath)!;
        var rows = result.Rows.Zip(runtime.Plan.Items, (row, item) => new SuiteItemResult(row.Id, row.Status,
            row.Detail ?? "", row.Attempts, row.Unstable, row.Lease?.Challenge,
            row.Evidence == null ? null : Path.GetFullPath(row.Evidence, folder), item.JarHashes.FirstOrDefault(),
            row.Lease?.Node, $"{item.Server} {item.Minecraft} {item.Build} · {item.Deployment} · {item.Case}", row.EvidenceHash));
        return new(task.Id, task.Kind, result.Status, rows.ToArray(), BatchId: result.Batch,
            ReportPath: Path.Combine(folder, "summary.json"));
    }

    private async Task<SuiteTaskResult> CompatAsync(RunnerHost host, SuitePreview task, CancellationToken ct)
    {
        var plan = task.Compatibility!;
        static string Scope(CompatItem i) => $"{i.Server} {i.Minecraft} {i.Build} · {i.Scope}";
        var limit = Math.Min(inputs.MaxParallel, host.MemoryLimitMb / 2560);
        string? blocker = !host.LocalEnabled ? "兼容专服仅支持本机执行" :
            !host.AllowServer || !host.EulaAccepted ? "需要允许本机专服并具备有效授权" :
            limit < 1 ? "兼容专服至少需要 2560 MiB 内存预算" : null;
        if (blocker != null)
            return new(task.Id, task.Kind, "BLOCKED", plan.Items.Select(i =>
                new SuiteItemResult(i.Id, "BLOCKED", i.Blocker ?? blocker, Scope: Scope(i))).ToArray(), blocker);

        var summary = await CompatBatch.RunAsync(host, plan, limit, TimeSpan.MaxValue, null, false, ct);
        var folder = Path.GetDirectoryName(summary.ReportPath)!;
        var path = Path.Combine(folder, "summary.json");
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        var rows = doc.RootElement.GetProperty("rows").Deserialize<CompatAttempt[]>(CompatPlan.Json)!;
        if (!rows.Select(r => r.Id).SequenceEqual(task.Items))
            throw new InvalidDataException("兼容报告条目与计划不一致");
        var items = rows.Select((r, index) => new SuiteItemResult(r.Id, r.Status, r.Detail ?? "", r.Attempt,
            EvidencePath: r.Evidence == null ? null : Path.GetFullPath(r.Evidence, folder),
            ReleaseSha256: plan.Items[index].Probe?.ModHash, Node: r.Attempt > 0 ? "local" : null,
            Scope: Scope(plan.Items[index]), EvidenceSha256: r.EvidenceHash)).ToArray();
        return new(task.Id, task.Kind, summary.Status, items, summary.StopReason, summary.Batch, path);
    }
}
