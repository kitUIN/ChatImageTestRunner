using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Runner.Services.Compatibility;

public sealed record CompatAttempt(string Id, int Attempt, string Status, DateTimeOffset? Started = null,
    DateTimeOffset? Ended = null, string? Detail = null, string? Evidence = null, string? EvidenceHash = null);

public sealed record CompatSummary(string Batch, string Status, string ReportPath, int Passed, int Failed,
    int Partial, int Blocked, int Running, int NotRun, int Cancelled, int Unstable, int PeakParallel, string? StopReason);

internal sealed class CompatJournal
{
    private readonly string folder, events;
    private readonly Dictionary<string, CompatAttempt> latest = [];
    private readonly HashSet<string> failures = [];
    private readonly CompatPlan plan;
    private int peak;
    public string Batch { get; }

    public CompatJournal(string dataDir, CompatPlan plan, string? resume)
    {
        this.plan = plan;
        Batch = resume ?? Guid.NewGuid().ToString("N");
        if (!Regex.IsMatch(Batch, @"\A[a-f0-9]{32}\z")) throw new ArgumentException("兼容批次号无效");
        folder = Path.GetFullPath(Path.Combine(dataDir, "reports", "compat-" + Batch));
        events = Path.Combine(folder, "results.jsonl");
        string snapshot = Path.Combine(folder, "plan.json");
        string inputs = JsonSerializer.Serialize(plan, CompatPlan.Json);
        if (resume == null)
        {
            Directory.CreateDirectory(folder);
            Atomic(snapshot, inputs);
        }
        else
        {
            if (!File.Exists(snapshot) || File.ReadAllText(snapshot) != inputs)
                throw new InvalidDataException("找不到原批次，或计划、选择、成品、运行环境已变化，请另开批次");
            if (File.Exists(events))
            {
                // Only a newline commits a journal entry. Trim an interrupted final append.
                byte[] bytes = File.ReadAllBytes(events);
                int length = Array.LastIndexOf(bytes, (byte)'\n') + 1;
                if (length != bytes.Length)
                {
                    using var stream = File.OpenWrite(events);
                    stream.SetLength(length);
                }
                foreach (var line in File.ReadLines(events))
                    Track(JsonSerializer.Deserialize<CompatAttempt>(line, CompatPlan.Json)
                        ?? throw new InvalidDataException("批次流水无效"));
            }
            foreach (var row in latest.Values.ToArray())
            {
                if (row.Status == "RUNNING")
                    Record(row with { Status = "CANCELLED", Ended = DateTimeOffset.Now, Detail = "上次执行中断" });
                if (row.Status == "PASS" && (row.Evidence == null ||
                    CompatPlan.Digest(Path.Combine(folder, row.Evidence)) != row.EvidenceHash))
                    throw new InvalidDataException($"{row.Id} 原通过收据缺失或已改变，不能复用");
            }
        }
        foreach (var item in plan.Items.Where(x => !x.Runnable && !latest.ContainsKey(x.Id)))
            Record(new(item.Id, 0, "BLOCKED", Detail: item.Blocker));
    }

    public CompatAttempt Last(string id) => latest.GetValueOrDefault(id) ?? new(id, 0, "NOT_RUN");

    private void Track(CompatAttempt row)
    {
        latest[row.Id] = row;
        if (row.Status == "FAIL") failures.Add(row.Id);
        peak = Math.Max(peak, latest.Values.Count(x => x.Status == "RUNNING"));
    }

    public void Record(CompatAttempt row)
    {
        if (row.Evidence != null)
            row = row with { Evidence = Path.GetRelativePath(folder, row.Evidence).Replace('\\', '/') };
        File.AppendAllText(events, JsonSerializer.Serialize(row, CompatPlan.Json) + "\n");
        Track(row);
    }

    public void Sample(CompatCapacity resources, int limit, int active, int pending)
    {
        var line = JsonSerializer.Serialize(new { at = DateTimeOffset.Now, resources, limit, active, pending }, CompatPlan.Json);
        File.AppendAllText(Path.Combine(folder, "load.jsonl"), line + "\n");
    }

    private static void Atomic(string path, string text)
    {
        File.WriteAllText(path + ".tmp", text);
        File.Move(path + ".tmp", path, true);
    }

    public CompatSummary Publish(string? stopReason = null)
    {
        var rows = plan.Items.Select(item => Last(item.Id)).ToArray();
        int Count(string status) => rows.Count(row => row.Status == status);
        int unstable = rows.Count(r => r.Status == "PASS" && failures.Contains(r.Id));
        string status = Count("RUNNING") > 0 ? "RUNNING" :
            Count("NOT_RUN") > 0 ? stopReason == null ? "QUEUED" : "INCOMPLETE" :
            Count("FAIL") + unstable > 0 ? "FAIL" : Count("CANCELLED") > 0 ? "CANCELLED" :
            Count("PARTIAL") > 0 ? "PARTIAL" : Count("BLOCKED") > 0 ? "BLOCKED" : "PASS";
        string path = Path.Combine(folder, "REPORT.md");
        var summary = new CompatSummary(Batch, status, path, Count("PASS"), Count("FAIL"), Count("PARTIAL"),
            Count("BLOCKED"), Count("RUNNING"), Count("NOT_RUN"), Count("CANCELLED"), unstable, peak, stopReason);
        Atomic(Path.Combine(folder, "summary.json"), JsonSerializer.Serialize(new { summary, rows }, CompatPlan.Json));
        static string Escape(string? value) => (value ?? "").ReplaceLineEndings(" ").Replace("|", "\\|")
            .Replace("<", "&lt;").Replace(">", "&gt;");
        var md = new StringBuilder("# ChatImage 第三方专服兼容测试\n\n");
        md.AppendLine($"批次 {Batch} · **{status}** · 更新于 {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} · 峰值并行 {peak}\n");
        md.AppendLine($"选中 {rows.Length} 项，最近通过 {summary.Passed}（其中先失败后通过 {unstable}），失败 {summary.Failed}，" +
            $"部分 {summary.Partial}，受阻 {summary.Blocked}，运行中 {summary.Running}，待测 {summary.NotRun}，取消 {Count("CANCELLED")}。\n");
        if (stopReason != null) md.AppendLine(stopReason + "\n");
        foreach (string state in new[] { "FAIL", "PARTIAL", "CANCELLED", "BLOCKED", "NOT_RUN" })
        {
            var ids = rows.Where(r => r.Status == state).Select(r => r.Id).ToArray();
            if (ids.Length > 0) md.AppendLine($"- **{state}**　{string.Join("、", ids)}");
        }
        md.AppendLine();
        md.AppendLine("只验收表中的专服分项。计划用例与客户端索引供后续补测，未验证图形、双端传输、重连、额外聊天插件或其他部署组合。\n");
        md.AppendLine("[输入快照](plan.json) · [全部尝试](results.jsonl) · [资源采样](load.jsonl) · [当前状态](summary.json)\n");
        md.AppendLine("| 计划 | 环境 | 专服分项 | 结果 | 尝试 | 用时 | 说明及证据 |");
        md.AppendLine("| --- | --- | --- | --- | ---: | ---: | --- |");
        foreach (var item in plan.Items)
        {
            var r = Last(item.Id);
            string info = Escape(r.Detail);
            if (r.Evidence != null) info += $" [收据]({r.Evidence})";
            string elapsed = r.Ended - r.Started is { } duration ? $"{duration.TotalSeconds:F1}s" : "";
            string scope = item.Scope + (item.Kind == "native" ? " " + item.Target : "");
            string state = r.Status == "PASS" && failures.Contains(r.Id) ? "PASS（不稳定）" : r.Status;
            md.AppendLine($"| {item.Id} | {Escape($"{item.Minecraft} {item.Server} {item.Build}")} | {Escape(scope)} | {state} | {r.Attempt} | {elapsed} | {info} |");
        }
        Atomic(path, md.ToString());
        return summary;
    }
}
