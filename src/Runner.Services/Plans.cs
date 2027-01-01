using System.IO.Compression;
using System.Text.Json;
using Runner.Build;
using Runner.Controller;
using Runner.Core;
using Runner.Minecraft;
using Runner.Reporting;

namespace Runner.Services;

public sealed record BatchView(string Id, string Mode, string Status, string Summary, string ReportPath, bool Finished);

public sealed partial class RunnerHost
{
    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    private volatile string? consentPath;
    public bool AllowClient { get; set; } = true;
    public bool AllowServer { get; set; }
    public bool AllowNetwork { get; set; }
    private string ConsentFile => Path.Combine(DataDir, "eula.json");
    public const string EulaUrl = "https://www.minecraft.net/eula";

    public bool EulaAccepted => ConsentValid(consentPath ?? ConsentFile);

    private static bool ConsentValid(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > 4096 || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            var data = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(path), Protocol.Json);
            return data.GetProperty("accepted").ValueKind == JsonValueKind.True &&
                data.GetProperty("url").GetString() == EulaUrl;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or KeyNotFoundException or InvalidOperationException)
        {
            return false;
        }
    }

    // Only a local operator can select a previously opted-in local checkout.
    // Neither the project path nor its consent file travels in a task.
    public void UseProjectConsent(string project)
    {
        string path = Path.GetFullPath(Path.Combine(project, "tests", ".local", "eula.json"));
        if (new Uri(path).IsUnc || !ConsentValid(path))
            throw new UnauthorizedAccessException("指定的本机 ChatImage 工程没有有效的专服授权");
        consentPath = path;
    }

    public void SetEulaConsent(bool accepted)
    {
        consentPath = null;
        if (!accepted)
        {
            File.Delete(ConsentFile);
            return;
        }
        File.WriteAllText(ConsentFile + ".tmp", Protocol.Encode(new { accepted, url = EulaUrl, accepted_at = DateTimeOffset.UtcNow }));
        File.Move(ConsentFile + ".tmp", ConsentFile, true);
    }

    public IReadOnlyList<BatchView> Batches => queue.Batches.Select(b =>
        new BatchView(b.Id, b.Mode, b.Status, b.Summary, b.ReportPath, b.Finished)).ToArray();

    public (IReadOnlyList<JobView> Jobs, IReadOnlyList<BatchView> Batches) ReadDashboard()
    {
        var snapshot = queue.ReadDashboard();
        return (snapshot.Jobs, snapshot.Batches.Select(b =>
            new BatchView(b.Id, b.Mode, b.Status, b.Summary, b.ReportPath, b.Finished)).ToArray());
    }

    public Task<string> QueuePlanAsync(string projectRoot, TestPlan plan, bool buildFromSource = false)
    {
        if (!Directory.Exists(projectRoot)) throw new DirectoryNotFoundException("请选择 ChatImage 项目根目录");
        var group = queue.EnqueueBatch(projectRoot, plan, buildFromSource);
        Prepare(group);
        return Task.FromResult(group[0].View.BatchId);
    }

    public void CancelBatch(string batchId)
    {
        foreach (var job in queue.Pending.Where(j => j.View.BatchId == batchId)) Cancel(job.View.Id);
    }

    public Task RetryAsync(string jobId)
    {
        Prepare(queue.Retry(jobId));
        return Task.CompletedTask;
    }

    private void CheckLocalAdmission()
    {
        if (!LocalEnabled || server != null) return;
        var pending = queue.Pending.Where(j => j.View.Status == "QUEUED" && j.Owner == null && j.Plan != null).ToArray();
        if (pending.Length == 0) return;
        var capacity = executor.Inspect(LocalEnabled, MemoryLimitMb);
        // Actual free memory varies during other sessions. Only block a permanently
        // insufficient configured budget. Wait for transient shortages to clear.
        capacity = capacity with { FreeMb = MemoryLimitMb };
        foreach (var job in pending)
        {
            if (capacity.Missing(job.Plan!) is { } reason) queue.BlockQueued(job.View.Id, reason);
        }
    }

    private void PrepareSession(Job job, BuildResult files, Dictionary<string, string> sources)
    {
        var cases = job.View.Cases;
        bool boot = cases == "boot";
        bool server = cases[0] == 'S';
        bool needsServer = cases[0] is 'S' or 'R' or 'N';
        if (!server && !boot && files.BootOnly)
            throw new InvalidOperationException("发行包仅有兼容启动驱动，请选择从源码构建完整驱动");
        var plan = new BootPlan(boot ? Protocol.Target : Protocol.SessionTarget, ForgeRuntime.LockSha256,
            new(files.ReleaseSha256, new FileInfo(files.ReleasePath).Length),
            new(files.DriverSha256, new FileInfo(files.DriverPath).Length), files.CoreSha256,
            boot ? null : cases, job.View.BatchId == "" ? null : job.View.BatchId,
            needsServer ? ServerRuntime.LockSha256 : null, files.RequireBookChecks && cases.Split(',').Contains("chat"));
        plan.Validate(ForgeRuntime.LockSha256);
        var dependencies = ForgeRuntime.Files.Where(f => !server || f.Path.StartsWith("java/"));
        if (needsServer) dependencies = dependencies.Concat(ServerRuntime.Files);
        var sessionFiles = new Dictionary<string, string>
        {
            [files.ReleaseSha256] = files.ReleasePath,
            [files.DriverSha256] = files.DriverPath
        };
        foreach (var file in dependencies)
        {
            if (!sources.TryGetValue(file.Sha256, out var path))
                throw new FileNotFoundException("主节点缺少锁定依赖 " + file.Path);
            sessionFiles[file.Sha256] = path;
        }
        queue.Ready(job.View.Id, new(plan, sessionFiles));
    }

    public async Task<string> ExportAsync(string destinationDirectory)
    {
        var jobs = Runner.Storage.JobStore.Read(DataDir);
        Directory.CreateDirectory(destinationDirectory);
        var file = Path.Combine(destinationDirectory, $"ChatImage-{Protocol.RunId()}.zip");
        await Task.Run(() =>
        {
            using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
            // Generate a public event log from structured states. Free text, JVM output,
            // paths, screenshots, player chat and local device credentials never enter this archive.
            using (var log = new StreamWriter(zip.CreateEntry("events.jsonl").Open()))
                foreach (var item in jobs)
                    log.WriteLine(Protocol.Encode(new { item.View.Id, item.View.Cases, item.View.Attempt, item.View.Status,
                        item.View.BatchId, item.Owner?.RunId, item.Owner?.PlanId, releaseSha256 = item.Owner?.Plan.Release.Sha256 }));
            // Do not pick up user-edited files, extra files or links from an existing report directory.
            void AddReport(string folder, TestPlan plan, IEnumerable<CaseOutcome> rows)
            {
                var files = Reports.Render(plan, rows.Select(BootQueue.ToObservation).ToList());
                using (var output = new StreamWriter(zip.CreateEntry(folder + "/report.json").Open())) output.Write(files.Json);
                using (var output = new StreamWriter(zip.CreateEntry(folder + "/report.md").Open())) output.Write(files.Markdown);
            }
            foreach (var group in jobs.Where(j => j.Project != "" && j.View.BatchId.Length > 0).GroupBy(j => j.View.BatchId))
            {
                if (!group.All(j => j.View.Finished) || !Guid.TryParseExact(group.Key, "N", out _)) continue;
                var head = group.First();
                var plan = Reports.Plan(head.Mode, head.StrictRelease ? [] : head.BatchCases?.Split(',') ??
                    group.SelectMany(j => j.View.Cases.Split(',')).ToArray());
                AddReport("batch-" + group.Key, plan, group.SelectMany(j => j.Outcomes ?? []));
            }
            foreach (var job in jobs.Where(j => j.Project != "" && j.View.Finished))
            {
                if (!Guid.TryParseExact(job.View.Id, "N", out _)) continue;
                var plan = Reports.Plan(job.Mode, job.View.Cases.Split(','));
                var rows = job.Outcomes ?? [new CaseOutcome("boot", job.View.Status == "CANCELLED" ? "NOT_RUN" : job.View.Status,
                    job.View.Step, job.Owner?.RunId ?? "", job.View.Node, Math.Max(1, job.Attempt))];
                if (job.Plan?.IsNetwork == true)
                    rows = [.. rows, .. jobs.Where(j => j.View.BatchId == job.View.BatchId && j.Plan?.IsServer == true)
                        .SelectMany(j => j.Outcomes ?? [])];
                AddReport(job.View.Id, plan, rows);
            }
        });
        return file;
    }
}
