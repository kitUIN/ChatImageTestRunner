using Runner.Core;
using Runner.Testing;
using Runner.Reporting;

namespace Runner.Controller;

public sealed record SessionManifest(Assignment Task, int ExitCode, string LogSha256, string FrameSha256, Artifact? Bundle = null)
{
    public static int ReplayBatch(IReadOnlyList<Job> records, string batchId)
    {
        if (!Guid.TryParseExact(batchId, "N", out _)) throw new ArgumentException("批次编号无效");
        var jobs = records.Where(j => j.Project.Length > 0 && j.View.BatchId == batchId).ToArray();
        if (jobs.Length == 0) throw new InvalidDataException("未找到主节点批次");
        var first = jobs[0];
        var selected = Reports.Plan(first.Mode, first.StrictRelease ? [] :
            first.BatchCases?.Split(',') ?? jobs.SelectMany(j => j.View.Cases.Split(',')).ToArray());
        if (!jobs.Select(j => j.View.Cases).Order().SequenceEqual(
            selected.Sessions.Select(s => string.Join(',', s.Cases)).Order()) || selected.Unimplemented.Length != 0)
            throw new InvalidDataException("缺少必测会话或驱动");
        foreach (var job in jobs)
        {
            var task = Replay(job).Task;
            if (task.Plan.BatchId != batchId || string.Join(',', task.Plan.Cases) != job.View.Cases ||
                job.Mode != first.Mode || job.BatchCases != first.BatchCases || job.StrictRelease != first.StrictRelease ||
                first.Plan?.Release != task.Plan.Release || first.Plan.Driver != task.Plan.Driver ||
                first.Plan.CoreSha256 != task.Plan.CoreSha256 || first.Plan.RuntimeSha256 != task.Plan.RuntimeSha256 ||
                job.Outcomes == null || job.Outcomes.Any(row => row.Status == "FAIL") ||
                !job.Outcomes.Where(r => r.Status == "PASS" && r.RunId == task.RunId &&
                    r.Attempt == task.Attempt && r.Node == task.Node).Select(r => r.Case).SequenceEqual(task.Plan.Cases))
                throw new InvalidDataException("本轮会话、制品或尝试记录与批次不匹配，或存在未消除的失败");
        }
        return selected.Cases.Length - selected.Exempt.Length;
    }

    // Re-open the on-disk files, even if a previous report says PASS.
    // The independent receipt in SQLite also covers the entire assignment and the exit code.
    public static SessionManifest Replay(Job job)
    {
        if (job.View.Status != "PASS" || job.Owner == null || job.Plan == null ||
            job.View.Id != job.Owner.JobId || job.Plan != job.Owner.Plan || job.Attempt != job.Owner.Attempt)
            throw new InvalidDataException("缺少已通过的主节点会话记录");
        var dir = job.View.EvidencePath;
        job.Owner.Validate(job.View.Node, job.Plan.RuntimeSha256);
        if (job.Plan.Session != null)
        {
            var archived = Protocol.Decode<BootResult>(File.ReadAllText(Checked("result.json", 65536)));
            if (archived.Task != job.Owner || archived.Failure != null || archived.ExitCode != 0 ||
                Protocol.Digest(archived) != job.Receipt || archived.Bundle == null ||
                Path.GetFileName(dir) != archived.Task.RunId || !Directory.Exists(Path.Combine(dir, "proof")))
                throw new InvalidDataException("归档与主节点收据不一致");
            ProofBundle.Extract(Checked("proof.zip", ProofBundle.MaxBytes), dir, archived);
            var issue = SessionReview.Verify(dir, archived.Task, archived.ExitCode).FirstOrDefault(r => r.Status != "PASS");
            if (issue != null) throw new InvalidDataException(issue.Detail);
            return new(archived.Task, archived.ExitCode, archived.LogSha256, archived.FrameSha256, archived.Bundle);
        }
        var manifest = Protocol.Decode<SessionManifest>(File.ReadAllText(Checked("session.json", 65536)));
        if (manifest.Task != job.Owner || Path.GetFileName(dir) != job.Owner.RunId)
            throw new InvalidDataException("会话记录与任务不匹配");
        var log = File.ReadAllText(Checked("events.log", 65536));
        var frame = File.ReadAllBytes(Checked("boot.png", 2097152));
        var result = new BootResult(manifest.Task, manifest.ExitCode, log, frame, manifest.LogSha256, manifest.FrameSha256);
        result.CheckFiles();
        if (job.Receipt == null || Protocol.Digest(result) != job.Receipt || manifest.FrameSha256 != job.FrameSha256)
            throw new InvalidDataException("证据与主节点收到的原始记录不一致");
        BootEvidence.Verify(job.Owner.RunId, job.Plan.Release.Sha256, manifest.ExitCode, log, frame);
        return manifest;

        string Checked(string file, long limit)
        {
            var path = new FileInfo(Path.Combine(dir, file));
            if (!path.Exists || path.Length > limit || path.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException($"证据缺失或文件异常 {file}");
            return path.FullName;
        }
    }
}
