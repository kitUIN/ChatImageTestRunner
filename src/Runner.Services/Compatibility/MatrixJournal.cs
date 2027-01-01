using System.Text;
using System.Text.Json;
using Runner.Core;

namespace Runner.Services.Compatibility;

public sealed record MatrixLease(string Batch, string Id, string Node, int Attempt, string Challenge,
    MatrixCapability Runtime);
public sealed record MatrixRow(string Id, string Status, int Attempts = 0, bool Unstable = false,
    string? Detail = null, MatrixLease? Lease = null, DateTimeOffset? Started = null,
    DateTimeOffset? Ended = null, string? Evidence = null, string? EvidenceHash = null, bool Retry = false,
    string? Category = null, string? Cause = null, Artifact? Archive = null, string? Stage = null,
    string? Diagnostic = null, string? ReusedFrom = null);
public sealed record MatrixResult(string Batch, string Status, string ReportPath, string PlanHash, string ManifestHash,
    DateTimeOffset Started, DateTimeOffset Updated, int PeakParallel, MatrixRow[] Rows, string Scope = "matrix")
{
    public int ExitCode => Status switch { "PASS" => 0, "CANCELLED" => 130, _ => 1 };
    public Dictionary<string, int> Counts => Rows.GroupBy(r => r.Status).ToDictionary(g => g.Key, g => g.Count());
    public int Unstable => Rows.Count(r => r.Unstable);
    public int PlanRows => Rows.Select(r => r.Id.Split('.')[0]).Distinct().Count();
    public int StableRows => Rows.GroupBy(r => r.Id.Split('.')[0]).Count(g => g.All(r => r.Status == "PASS" && !r.Unstable));
    public static void MarkInterrupted(string dir, string batch, string status, string? error = null) => MatrixJournal.Interrupt(dir,batch,status,error);
    public static MatrixResult Read(string dataDir, string batch, bool verify = false)
    {
        string file = Path.Combine(MatrixJournal.Folder(dataDir, batch), "summary.json");
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var result = JsonSerializer.Deserialize<MatrixResult>(stream, CompatPlan.Json);
        if (result?.Batch != batch) throw new InvalidDataException("矩阵报告与批次不一致");
        if (verify) MatrixJournal.Verify(dataDir, result);
        return result;
    }
}

// The append-only log is authoritative. Reports can always be rebuilt after a crash.
// Persist proof before committing a PASS, and verify the original bytes again on resume.
internal sealed partial class MatrixJournal
{
    private sealed record Snapshot(int Version, MatrixPlan Plan, string Release, string ProfileHash, DateTimeOffset Started);
    private readonly string folder, events;
    private readonly MatrixRuntime runtime;
    private readonly Dictionary<string, MatrixRow> latest = [];
    private readonly DateTimeOffset started;
    private int peak;
    private readonly HashSet<string> failed = [];
    public string Batch { get; }
    public bool Dirty { get; private set; } = true;

    internal static string Folder(string dataDir, string batch)
    {
        if (batch.Length != 32 || !batch.All(char.IsAsciiHexDigitLower))
            throw new ArgumentException("无效的矩阵批次编号");
        return Path.GetFullPath(Path.Combine(dataDir, "reports", "matrix-" + batch));
    }

    public MatrixJournal(string dataDir, MatrixRuntime runtime, string? resume, DateTimeOffset now)
    {
        this.runtime = runtime;
        var reports = Path.Combine(dataDir, "reports");
        var pointer = Path.Combine(reports, $"current-{Protocol.Digest(runtime.Plan)}.txt");
        if (resume == "auto") resume = File.Exists(pointer) ? File.ReadAllText(pointer) : null;
        Batch = resume ?? Guid.NewGuid().ToString("N");
        folder = Folder(dataDir, Batch);
        events = Path.Combine(folder, "results.jsonl");
        var snapshot = Path.Combine(folder, "plan.json");
        if (resume == null || runtime.Ticket == resume && !File.Exists(snapshot))
        {
            started = now;
            Directory.CreateDirectory(Path.Combine(folder, "receipts"));
            File.WriteAllBytes(events, []);
            Write(snapshot, new Snapshot(1, runtime.Plan, runtime.Release, runtime.ProfileHash, started));
            Atomic(pointer, Encoding.UTF8.GetBytes(Batch));
            if (runtime.ReuseBatch != null)
                ImportStable(dataDir, runtime.ReuseBatch);
        }
        else
        {
            var saved = JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(snapshot), CompatPlan.Json);
            if (saved is not { Version: 1 } || saved.Release != runtime.Release ||
                Protocol.Digest(saved.Plan) != Protocol.Digest(runtime.Plan) || saved.ProfileHash != runtime.ProfileHash)
                throw new InvalidDataException("矩阵输入、选项、运行环境或驱动变化，请另开批次");
            started = saved.Started;
            if (File.Exists(events)) Replay(dataDir);
        }

        foreach (var item in runtime.Plan.Items)
            if (item.Blocker != null && !latest.ContainsKey(item.Id))
                Record(new(item.Id, "BLOCKED", Detail: item.Blocker, Ended: now));
    }

    internal static void Interrupt(string dir, string batch, string status, string? error)
    {
        if (status is not ("INTERRUPTED" or "CANCELLED" or "PAUSED")) throw new InvalidDataException("无效中断状态");
        var folder = Folder(dir,batch);
        var current = MatrixResult.Read(dir,batch);
        if (current.Status is "PAUSED" or "CANCELLED" or "INTERRUPTED") return;
        // A controller-side replay error also invalidates a preliminary PASS from the lease journal.
        // A read-side tombstone must not erase an unacknowledged remote lease from the journal.
        // Resume still fences it for the entire lease lifetime.
        var now = DateTimeOffset.UtcNow;
        var rows = current.Rows.Select(row => row.Status == "RUNNING" ?
            row with { Status = "CANCELLED", Ended = now, Detail = "控制器意外退出", Category = "INFRASTRUCTURE_FAILURE" } : row).ToArray();
        Write(Path.Combine(folder,"summary.json"),current with { Status = status, Rows = rows, Updated = now });
        Write(Path.Combine(folder,"ai.json"),new { batch,status,category="INFRASTRUCTURE_FAILURE",error,
            reportPath=Path.Combine(folder,"REPORT.md") });
        Atomic(Path.Combine(folder,"REPORT.md"), Encoding.UTF8.GetBytes($"# {status} · {batch}\n\n控制器中断或复核未完成。恢复时将核对流水和租约。详见 ai.json。\n"));
    }

    private void ImportStable(string dir, string source)
    {
        if (source == Batch) throw new InvalidDataException("不能复用本轮进行中的证据");
        var previous = MatrixResult.Read(dir, source, true);
        foreach (var row in previous.Rows.Where(runtime.CanReuse))
        {
            var old = row.Lease!;
            var proof = File.ReadAllBytes(Path.Combine(Folder(dir, source), row.Evidence!));
            // Preserve the original challenge and provenance. No synthetic execution event.
            Record(row with { Lease = old with { Batch = Batch }, ReusedFrom = source,
                Detail = "已复核独立证据 " + source }, proof);
        }
    }

    private void Replay(string dataDir)
    {
        using (var stream = File.Open(events, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            // A newline is the commit marker. Truncate only a torn final append.
            long length = stream.Length;
            while (length > 0)
            {
                stream.Position = length - 1;
                if (stream.ReadByte() == '\n') break;
                length--;
            }
            if (length != stream.Length) stream.SetLength(length);
        }
        foreach (var line in File.ReadLines(events))
        {
            var row = JsonSerializer.Deserialize<MatrixRow>(line, CompatPlan.Json)
                ?? throw new InvalidDataException("矩阵流水为空");
            if (!runtime.Items.TryGetValue(row.Id, out var item) ||
                row.Lease is { } l && (l.Batch != Batch || l.Id != row.Id || l.Attempt != row.Attempts ||
                    !Guid.TryParseExact(l.Challenge, "N", out _) || !l.Runtime.ValidFor(item, Protocol.Digest(item))) ||
                row.Status == "RUNNING" && (row.Lease == null || row.Started == null))
                throw new InvalidDataException("矩阵流水身份无效");
            if (row.Status is "PASS" or "PARTIAL")
            {
                var previous = Last(row.Id);
                bool stoppedRetry = previous.Status == "PARTIAL" &&
                    row == (previous with { Retry = false, Detail = row.Detail });
                if (row.Lease is not { } lease || row.Evidence != EvidenceName(lease) ||
                    (row.ReusedFrom == null ? previous.Lease != lease || previous.Status != "RUNNING" && !stoppedRetry :
                        previous.Status != "NOT_RUN" || row.Archive == null || row.Status != "PASS"))
                    throw new InvalidDataException($"{row.Id} 收据与尝试不一致");
                VerifyRow(folder, row, item, runtime.Release, dataDir);
            }
            Track(row);
        }
    }

    private static void VerifyRow(string folder, MatrixRow row, MatrixItem item, string release, string? localData = null)
    {
        if (row.Lease is not { } lease || lease.Id != item.Id || lease.Attempt != row.Attempts ||
            !Guid.TryParseExact(lease.Challenge, "N", out _) || row.Evidence != EvidenceName(lease))
            throw new InvalidDataException($"{row.Id} 收据与分项身份不符");
        if (row.ReusedFrom != null)
        {
            if (localData == null || row.ReusedFrom == lease.Batch || row.Status != "PASS" || row.Archive == null)
                throw new InvalidDataException("复用来源无效");
            var source = MatrixResult.Read(localData, row.ReusedFrom).Rows.Single(r => r.Id == row.Id);
            if (source.Unstable || source.Status != "PASS" || source.EvidenceHash != row.EvidenceHash ||
                source.Archive != row.Archive || source.Lease != (lease with { Batch = row.ReusedFrom }))
                throw new InvalidDataException("复用证据身份不符");
        }
        var file = Path.Combine(folder, row.Evidence);
        if (!File.Exists(file) || new FileInfo(file).Length > 262144 ||
            File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"{row.Id} 收据缺失、过大或为链接");
        var bytes = File.ReadAllBytes(file);
        if (Protocol.Hash(bytes) != row.EvidenceHash)
            throw new InvalidDataException($"{row.Id} 收据摘要变化，不能复用");
        lease.Runtime.Verify(item, release, lease.Challenge, bytes, row.Status);
        if (row.Archive != null && localData != null)
        {
            MatrixArchive.Verify(localData, lease, row.Archive, bytes);
            return;
        }
        if (lease.Runtime.EnvironmentHash != null) throw new InvalidDataException("托管收据缺少证据包");
        if (localData == null || lease.Node != "local") return;
        if (!lease.Runtime.BuiltIn) MatrixDrivers.Replay(localData, lease.Challenge, bytes);
        else if (MatrixForge.Supports(item))
            MatrixForge.Replay(localData, item, lease.Challenge, bytes, row.Status, lease.Runtime.Fingerprint);
    }

    private static Snapshot ReadSnapshot(string folder, MatrixResult result)
    {
        var saved = JsonSerializer.Deserialize<Snapshot>(File.ReadAllBytes(Path.Combine(folder, "plan.json")), CompatPlan.Json);
        if (saved is not { Version: 1 } || saved.Plan.PlanHash != result.PlanHash || saved.Started != result.Started ||
            saved.Plan.ManifestHash != result.ManifestHash ||
            !result.Rows.Select(r => r.Id).SequenceEqual(saved.Plan.Items.Select(i => i.Id)))
            throw new InvalidDataException("矩阵报告与冻结计划不一致");
        return saved;
    }

    public static void Verify(string dataDir, MatrixResult result)
    {
        if (result.Status == "RUNNING") throw new InvalidDataException("矩阵尚未结束");
        var folder = Folder(dataDir, result.Batch);
        var saved = ReadSnapshot(folder, result);
        var latest = new Dictionary<string, MatrixRow>();
        var failed = new HashSet<string>();
        var items = saved.Plan.Items.ToDictionary(item => item.Id);
        foreach (string line in File.ReadLines(Path.Combine(folder, "results.jsonl")))
        {
            var row = JsonSerializer.Deserialize<MatrixRow>(line, CompatPlan.Json);
            if (row == null || !items.TryGetValue(row.Id, out var item) ||
                row.Lease != null && row.Lease.Batch != result.Batch)
                throw new InvalidDataException("矩阵流水与批次不符");
            if (row.Status is "FAIL" or "PARTIAL" or "TIMEOUT") failed.Add(row.Id);
            if (row.Status is "PASS" or "PARTIAL")
            {
                if (item.Blocker != null || (row.ReusedFrom == null ? latest.GetValueOrDefault(row.Id)?.Lease != row.Lease :
                        latest.ContainsKey(row.Id)) ||
                    row.Status == "PASS" && row.Unstable != failed.Contains(row.Id))
                    throw new InvalidDataException($"{row.Id} 租约或重试记录不符");
                VerifyRow(folder, row, item, saved.Release, dataDir);
            }
            latest[row.Id] = row;
        }
        if (result.Rows.Any(row => row != (latest.GetValueOrDefault(row.Id) ?? new MatrixRow(row.Id, "NOT_RUN"))) ||
            result.Status is not ("TIMEOUT" or "CANCELLED" or "PAUSED" or "INTERRUPTED") && result.Status != Verdict(result.Rows))
            throw new InvalidDataException("矩阵报告与尝试流水不符");
    }

    public MatrixRow Last(string id) => latest.GetValueOrDefault(id) ?? new(id, "NOT_RUN");
    public bool FailedBefore(string id) => failed.Contains(id);
    private static string EvidenceName(MatrixLease lease) => $"receipts/{lease.Challenge}.json";

    public void Record(MatrixRow row, byte[]? proof = null)
    {
        if (proof != null)
        {
            string name = EvidenceName(row.Lease!);
            Atomic(Path.Combine(folder, name), proof);
            row = row with { Evidence = name, EvidenceHash = Protocol.Hash(proof) };
        }
        if (row.Diagnostic != null && row.Lease != null && row.Diagnostic != "diagnostics/" + row.Lease.Challenge + ".txt")
        {
            var name = "diagnostics/" + row.Lease.Challenge + ".txt";
            Directory.CreateDirectory(Path.Combine(folder, "diagnostics"));
            Atomic(Path.Combine(folder, name), Encoding.UTF8.GetBytes(row.Diagnostic));
            row = row with { Diagnostic = name };
        }
        using var stream = new FileStream(events, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(JsonSerializer.SerializeToUtf8Bytes(row, CompatPlan.Json));
        stream.WriteByte((byte)'\n');
        stream.Flush(true);
        Track(row);
        Dirty = true;
    }

    private void Track(MatrixRow row)
    {
        if (row.Status is "FAIL" or "PARTIAL" or "TIMEOUT") failed.Add(row.Id);
        latest[row.Id] = row;
        peak = Math.Max(peak, latest.Values.Count(r => r.Status == "RUNNING"));
    }

    private readonly Dictionary<string,(DateTimeOffset At, MatrixPoll Poll, long High, long Low)> nodes = [];
    internal double PeakMemory(string node) => nodes.TryGetValue(node, out var n) ? n.High - n.Low : 0;

    public void Sample(string node, DateTimeOffset now, MatrixPoll poll, int active)
    {
        var entry = new { at = now, node, poll.Resources, poll.Layers, advertised = poll.Capabilities.Count, active };
        if (poll.Health != null)
        {
            var ram = poll.Resources.FreeMb;
            var prior = nodes.GetValueOrDefault(node);
            nodes[node] = (now,poll,Math.Max(prior.High, ram),prior.Low == 0 ? ram : Math.Min(prior.Low,ram));
            Write(Path.Combine(folder, "nodes.json"), nodes.Select(pair => new { node = pair.Key,
                lastSeen = pair.Value.At, expires = pair.Value.At + MatrixCoordinator.Lifetime,
                pair.Value.Poll.Resources, pair.Value.Poll.Layers, pair.Value.Poll.Health }));
        }
        File.AppendAllText(Path.Combine(folder, "load.jsonl"), JsonSerializer.Serialize(entry, CompatPlan.Json) + "\n");
    }

    private static void Atomic(string path, byte[] bytes)
    {
        using (var stream = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(true);
        }
        File.Move(path + ".tmp", path, true);
    }

    private static void Write(string path, object value) => Atomic(path, JsonSerializer.SerializeToUtf8Bytes(value, CompatPlan.Json));

    private static string Verdict(MatrixRow[] rows) =>
        rows.Any(r => r.Status is "RUNNING" or "NOT_RUN" || r.Retry) ? "RUNNING" :
            rows.Any(r => r.Status is "FAIL" or "TIMEOUT" || r.Unstable) ? "FAIL" :
            rows.Any(r => r.Status == "PARTIAL") ? "PARTIAL" :
            rows.All(r => r.Status == "PASS") ? "PASS" : "BLOCKED";

    public MatrixResult Publish(DateTimeOffset now, string? forced = null, string? pauseReason = null)
    {
        var plan = runtime.Plan;
        var rows = plan.Items.Select(item => Last(item.Id)).ToArray();
        string status = forced ?? Verdict(rows);
        bool serversOnly = plan.Items.All(i => i.Case == "server");
        var result = new MatrixResult(Batch, status, Path.Combine(folder, "REPORT.md"), plan.PlanHash,
            plan.ManifestHash, started, now, peak, rows, serversOnly ? "server-only" : "matrix");
        var incomplete = rows.Where(r => r.Status != "PASS" || r.Unstable).Select(r => r.Id).ToHashSet();
        Write(Path.Combine(folder, "remaining.json"), plan.Items.Where(i => incomplete.Contains(i.Id)).ToArray());
        var md = new StringBuilder("# ChatImage 兼容矩阵\n\n");
        md.AppendLine($"**{status}** · {Batch} · {now:u} · 峰值并行 {peak}\n");
        if (pauseReason != null) md.AppendLine(Safe(pauseReason) + "\n");
        string coverage = serversOnly ? "仅专服基线稳定通过" : "整行稳定通过";
        md.AppendLine($"{coverage} {result.StableRows}/{result.PlanRows}，分项 {rows.Length}，" +
            string.Join("，", result.Counts.Select(k => $"{k.Key} {k.Value}")) + $"，不稳定 {result.Unstable}。\n");
        md.AppendLine("[冻结计划](plan.json) · [尝试记录](results.jsonl) · [待处理分项](remaining.json) · [结果](summary.json)\n");
        md.AppendLine("| 分项 | 环境 | 部署 | 节点 | 尝试 | 结果 | 说明 |");
        md.AppendLine("| --- | --- | --- | --- | ---: | --- | --- |");
        static string Safe(string? value) => (value ?? "").ReplaceLineEndings(" ").Replace("|", "\\|")
            .Replace("<", "&lt;").Replace(">", "&gt;").Replace("[", "\\[");
        foreach (var (item, row) in plan.Items.Zip(rows))
        {
            string proof = row.Evidence == null ? "" : $" [收据]({row.Evidence})";
            string flag = row.Unstable ? "（不稳定）" : row.Retry ? "（等待重试）" : "";
            md.AppendLine($"| {item.Id} | {Safe($"{item.Minecraft} {item.Server} {item.Build}")} | " +
                $"{Safe(item.Deployment)} | {Safe(row.Lease?.Node)} | {row.Attempts} | {row.Status}{flag} | {Safe(row.Detail)}{proof} |");
        }
        Atomic(result.ReportPath, Encoding.UTF8.GetBytes(md.ToString()));
        Write(Path.Combine(folder, "summary.json"), result);
        if (status != "RUNNING")
        {
            var failures = rows.Where(r => r.Status != "PASS" || r.Unstable)
                .GroupBy(r => (category: r.Category ?? (r.Unstable ? "UNSTABLE" : r.Status), r.Cause))
                .Select(g => new { g.Key.category, g.Key.Cause, count = g.Count(), sample = g.First().Id,
                    suggestion = MatrixFailure.Suggest(g.Key.category) });
            Write(Path.Combine(folder, "ai.json"), new { result.Batch, status, result.Counts, result.Unstable, pauseReason,
                reused = rows.Count(r => r.ReusedFrom != null), failures, result.ReportPath,
                evidenceIndex = Path.Combine(folder, "evidence.json") });
            Write(Path.Combine(folder, "evidence.json"), rows.Select(row => new { row.Id, row.Status, row.Stage,
                row.Evidence, row.EvidenceHash, row.Diagnostic, row.ReusedFrom, row.Archive,
                archivePath = row.Archive == null ? null : MatrixArchive.PathFor(Path.GetFullPath(Path.Combine(folder,"../..")), row.Lease!) }));
        }
        Dirty = false;
        return result;
    }
}
