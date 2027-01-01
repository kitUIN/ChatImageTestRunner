using Runner.Core;
using Runner.Reporting;

namespace Runner.Controller;

public sealed record BatchState(string Id, string Mode, string Status, string Summary, string ReportPath, bool Finished);

public sealed partial class BootQueue
{
    private readonly Dictionary<string, BatchState> batches = [];
    public BatchState[] Batches { get { lock (gate) return batches.Values.Reverse().ToArray(); } }
    public (JobView[] Jobs, BatchState[] Batches) ReadDashboard()
    {
        lock (gate) return (History, Batches);
    }
    public Job[] Snapshot { get { lock (gate) return jobs.Values.ToArray(); } }

    public Job[] EnqueueBatch(string project, TestPlan plan, bool buildFromSource)
    {
        if (plan.NoChanges) throw new ArgumentException("所选变更没有关联用例");
        string id = Guid.NewGuid().ToString("N");
        var pending = plan.Sessions.Select(session =>
        {
            var view = new JobView(Guid.NewGuid().ToString("N"), "PREPARING", "准备批次制品", "", "", "",
                string.Join(',', session.Cases), id);
            return new Job(Path.GetFullPath(project), view, Mode: plan.Mode, BuildFromSource: buildFromSource,
                StrictRelease: plan.Mode == "release" && plan.Selection == "catalogue",
                BatchCases: string.Join(',', plan.Cases));
        }).ToArray();
        lock (gate)
        {
            store.WriteRange(pending);
            foreach (var job in pending) jobs.Add(job.View.Id, job);
            RefreshBatch(id);
        }
        return pending;
    }

    public Job Retry(string id)
    {
        lock (gate)
        {
            var prior = jobs[id];
            if (!prior.View.Finished || prior.View.Status == "PASS")
                throw new InvalidOperationException("只能重试已结束的失败、取消或阻塞会话");
            var retry = Save(prior with
            {
                Owner = null, Expires = null, Receipt = null, FrameSha256 = null,
                View = prior.View with { Status = "PREPARING", Step = "重新核验原批次制品", Node = "", ReportPath = "", EvidencePath = "" }
            });
            if (retry.View.BatchId != "") RefreshBatch(retry.View.BatchId);
            return retry;
        }
    }

    private bool CanRunNetwork(Job job)
    {
        var dependency = jobs.Values.FirstOrDefault(j => j.View.BatchId == job.View.BatchId && j.View.Cases == "S01,S02");
        if (dependency == null || dependency.View.Finished && dependency.View.Status != "PASS")
        {
            End(job, "BLOCKED", "专服原世界重启 S02 未通过，无法开始联机");
            return false;
        }
        if (!dependency.View.Finished)
        {
            Save(job with { View = job.View with { Step = "等待专服原世界重启 S02" } });
            return false;
        }
        if (dependency.Plan?.Release != job.Plan?.Release || dependency.Plan?.ServerLock != job.Plan?.ServerLock)
        {
            End(job, "BLOCKED", "联机与专服的发行包或依赖不一致");
            return false;
        }
        return true;
    }

    public static Observation ToObservation(CaseOutcome row) =>
        new(row.Case, row.Status, row.Attempt, row.Detail, row.RunId, row.Node);

    private void RefreshBatch(string id)
    {
        var group = jobs.Values.Where(j => j.View.BatchId == id).ToArray();
        var mode = group[0].Mode;
        int finished = group.Count(j => j.View.Finished);
        if (finished < group.Length)
        {
            batches[id] = new(id, mode, "RUNNING", $"已完成 {finished}/{group.Length} 个会话", "", false);
            return;
        }
        var selected = Reports.Plan(mode, group[0].StrictRelease ? [] :
            group[0].BatchCases?.Split(',') ?? group.SelectMany(j => j.View.Cases.Split(',')).ToArray());
        var rows = group.SelectMany(j => j.Outcomes ?? []).Select(ToObservation).ToArray();
        string dir = Path.Combine(dataDir, "reports", "batch-" + id);
        try
        {
            var exit = Reports.Write(dir, selected, rows);
            var verdicts = rows.GroupBy(r => r.Case).Select(g => g.Any(r => r.Status == "FAIL")
                ? "FAIL" : g.MaxBy(r => r.Attempt)!.Status).ToList();
            verdicts.AddRange(selected.Unimplemented.Select(_ => "BLOCKED"));
            verdicts.AddRange(selected.Exempt.Select(_ => "N/A"));
            string summary = string.Join(" · ", verdicts.GroupBy(s => s).Select(g => $"{g.Key} {g.Count()}"));
            string status = exit == 0 && group.All(j => j.View.Status == "PASS") ? "PASS"
                : verdicts.Contains("FAIL") ? "FAIL" : group.All(j => j.View.Status == "CANCELLED") ? "CANCELLED" : "BLOCKED";
            batches[id] = new(id, mode, status, summary, Path.Combine(dir, "report.md"), true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            batches[id] = new(id, mode, "BLOCKED", "批次报告无法写入，请检查磁盘和权限", "", true);
        }
    }

    public string? UploadPath(string deviceId, string jobId, string runId, string sha256, long size)
    {
        lock (gate)
        {
            if (!ProofBundle.Valid(new(sha256, size)) || !jobs.TryGetValue(jobId, out var job) ||
                job.View.Status != "RUNNING" || job.Owner?.Node != deviceId || job.Owner.RunId != runId ||
                job.Expires <= Now || job.Plan?.Session == null) return null;
            return Path.Combine(dataDir, "uploads", jobId, runId, sha256 + ".zip");
        }
    }

    private void ReviewSession(Job job, BootResult result)
    {
        var task = job.Owner!;
        string dir = Path.Combine(dataDir, "reports", task.JobId, task.RunId);
        var receipt = Protocol.Digest(result);
        job = job with { Receipt = receipt };
        try
        {
            result.CheckFiles();
            if (result.Bundle is not { } bundle || !ProofBundle.Valid(bundle) || result.Log != "" || result.Frame.Length != 0)
                throw new InvalidDataException("缺少有效会话证据包");
            var source = UploadPath(task.Node, task.JobId, task.RunId, bundle.Sha256, bundle.Size)
                ?? throw new InvalidDataException("回传与租约不匹配");
            Directory.CreateDirectory(dir);
            var zip = ProofBundle.Package(dir);
            if (File.Exists(source)) File.Move(source, zip, overwrite: true);
            ProofBundle.Extract(zip, dir, result);
            File.WriteAllText(Path.Combine(dir, "result.json"), Protocol.Encode(result));
            var rows = SessionReview.Verify(dir, task, result.ExitCode);
            var issue = rows.FirstOrDefault(r => r.Status != "PASS");
            End(job, issue == null ? "PASS" : "FAIL", issue == null ? $"证据已通过复核 {job.View.Cases}" :
                $"{issue.Case} · {issue.Detail}", dir, rows);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            End(job, "FAIL", $"证据复核失败，{ex.Message}", Directory.Exists(dir) ? dir : "");
        }
    }
}
