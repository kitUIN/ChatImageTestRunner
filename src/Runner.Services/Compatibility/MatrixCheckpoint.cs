using System.Text.Json;
using System.Text.Json.Serialization;
using Runner.Core;

namespace Runner.Services.Compatibility;

/// <summary>A read-only v1 view. Never a final report, lease authority or managed reuse source.</summary>
public sealed record MatrixCheckpoint(string Batch, string SnapshotStatus, DateTimeOffset Started,
    string Release, string PlanHash, string ManifestHash, MatrixRow[] Rows, [property: JsonIgnore] MatrixItem[] Items)
{
    public string Status => "CHECKPOINT";
    public Dictionary<string, string[]> JarHashes => Items.ToDictionary(i => i.Id, i => i.JarHashes);
    public string[] VerifiedStable => Rows.Where(Stable).Select(r => r.Id).ToArray();
    public string[] Retest => Rows.Where(r => !Stable(r)).Select(r => r.Id).ToArray();
    internal static bool Stable(MatrixRow row) => row is { Status: "PASS", Unstable: false, Retry: false };

    public static MatrixCheckpoint Read(string dataDir, string batch) =>
        MatrixJournal.Checkpoint(dataDir, MatrixResult.Read(dataDir, batch));

    public static MatrixCheckpoint FromSummary(string source)
    {
        var file = new FileInfo(source);
        var folder = file.Directory;
        if (file.Name != "summary.json" || folder?.Parent?.Name != "reports" ||
            folder.Parent.Parent == null || !folder.Name.StartsWith("matrix-", StringComparison.Ordinal))
            throw new InvalidDataException("须指定原数据目录的 reports/matrix-<batch>/summary.json");
        return Read(folder.Parent.Parent.FullName, folder.Name["matrix-".Length..]);
    }

    public ManagedPlan? Remaining(bool failed, MatrixRuntime? current = null)
    {
        var ids = Rows.Where(r => failed ? r.Status is "UNVERIFIED" or "FAIL" or "TIMEOUT" or "PARTIAL" || r.Unstable
            : !Stable(r) || current != null && !current.CanReuse(r)).Select(r => r.Id).ToArray();
        return ids.Length == 0 ? null : new(2, failed ? "retry" : "remaining", ids);
    }
}

internal sealed partial class MatrixJournal
{
    // An interrupted writer may have flushed a cancellation after publishing the last
    // running snapshot. Accept the snapshot only if it was one exact prefix of the log.
    internal static MatrixCheckpoint Checkpoint(string dataDir, MatrixResult report)
    {
        string folder = Folder(dataDir, report.Batch);
        var saved = ReadSnapshot(folder, report);
        if (File.Exists(Path.Combine(dataDir, "managed", report.Batch, "submission.json")))
            throw new InvalidDataException("托管批次请使用 verify --ticket 复核");
        var items = saved.Plan.Items.ToDictionary(i => i.Id);
        var snapshot = report.Rows.ToDictionary(r => r.Id);
        var latest = items.Keys.ToDictionary(id => id, id => new MatrixRow(id, "NOT_RUN"));
        int different = latest.Count(p => p.Value != snapshot[p.Key]);
        bool seen = different == 0;
        var challenges = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var failures = new HashSet<string>();
        var problems = new Dictionary<string, string>();

        // Never call resume's Replay here. It trims interrupted writes and may change the source.
        using var input = File.Open(Path.Combine(folder, "results.jsonl"), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > 0)
        {
            input.Position = input.Length - 1;
            if (input.ReadByte() != '\n') throw new InvalidDataException("矩阵流水结尾未完整提交");
            input.Position = 0;
        }
        using var reader = new StreamReader(input);
        while (reader.ReadLine() is { } line)
        {
            var row = JsonSerializer.Deserialize<MatrixRow>(line, CompatPlan.Json);
            if (row == null || !items.TryGetValue(row.Id, out var item))
                throw new InvalidDataException("矩阵流水与冻结分项不符");
            var previous = latest[row.Id];
            var lease = row.Lease;
            if (lease?.Runtime.EnvironmentHash != null || row.Archive != null || row.ReusedFrom != null)
                throw new InvalidDataException("托管证据不能作为旧版断点导入");
            if (lease != null && (lease.Batch != report.Batch || lease.Id != row.Id ||
                lease.Attempt != row.Attempts || string.IsNullOrWhiteSpace(lease.Node) ||
                !Guid.TryParseExact(lease.Challenge, "N", out _) || !lease.Runtime.ValidFor(item, Protocol.Digest(item))))
                throw new InvalidDataException($"{row.Id} 尝试与冻结分项不符");

            if (row.Status == "RUNNING")
            {
                if (lease == null || !challenges.Add(lease.Challenge) || item.Blocker != null ||
                    row.Started == null || row.Ended != null || previous.Status is "PASS" or "RUNNING" ||
                    previous.Attempts + 1 != row.Attempts || previous.Lease != null && previous.Lease.Runtime != lease.Runtime)
                    throw new InvalidDataException($"{row.Id} 启动租约或重试次数不符");
            }
            else
            {
                bool stoppedRetry = previous.Status is "PARTIAL" or "FAIL" or "TIMEOUT" &&
                    row == (previous with { Retry = false, Detail = row.Detail });
                bool pendingBlock = row.Status == "BLOCKED" && previous.Status is "NOT_RUN" or "BLOCKED" or "CANCELLED" &&
                    row.Attempts == previous.Attempts && lease == previous.Lease;
                if (row.Status is not ("FAIL" or "PARTIAL" or "PASS" or "BLOCKED" or "CANCELLED" or "TIMEOUT") ||
                    !stoppedRetry && !pendingBlock && (previous.Status != "RUNNING" || lease != previous.Lease ||
                        row.Started != previous.Started || row.Ended == null || row.Ended < row.Started))
                    throw new InvalidDataException($"{row.Id} 结果与在途租约不符");
                if (row.Status is "FAIL" or "PARTIAL" or "TIMEOUT") failures.Add(row.Id);
                if (row.Status is "PASS" or "PARTIAL")
                {
                    if (item.Blocker != null || row.Status == "PASS" && (row.Unstable != failures.Contains(row.Id) || row.Retry))
                        throw new InvalidDataException($"{row.Id} 阻塞或重试记录不符");
                    try
                    {
                        // The separate built-in Forge verifier extracts a ZIP into its workspace.
                        if (lease is { Node: "local", Runtime.BuiltIn: true } && MatrixForge.Supports(item))
                            throw new InvalidDataException("内置 Forge 需独立复核，断点检查不会解包");
                        VerifyRow(folder, row, item, saved.Release, dataDir);
                    }
                    catch (Exception e) when (e is not OutOfMemoryException and not OperationCanceledException)
                    {
                        problems.TryAdd(row.Id, e.Message);
                    }
                }
            }
            if (previous == snapshot[row.Id]) different++;
            if (row == snapshot[row.Id]) different--;
            seen |= different == 0;
            latest[row.Id] = row;
        }
        if (!seen || report.Status != "RUNNING" && (different != 0 ||
            report.Status is not ("TIMEOUT" or "CANCELLED" or "PAUSED" or "INTERRUPTED") && report.Status != Verdict(report.Rows)))
            throw new InvalidDataException("矩阵快照与已提交流水不符");

        var rows = saved.Plan.Items.Select(item => problems.TryGetValue(item.Id, out var problem)
            ? latest[item.Id] with { Status = "UNVERIFIED", Detail = problem, Retry = false }
            : latest[item.Id]).ToArray();
        return new(report.Batch, report.Status, saved.Started, saved.Release, report.PlanHash,
            report.ManifestHash, rows, saved.Plan.Items);
    }
}
