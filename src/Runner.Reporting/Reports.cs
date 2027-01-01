using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Unicode;

namespace Runner.Reporting;

public sealed record Observation(string Case, string Status, int Attempt, string Detail, string RunId, string Node);

public static partial class Reports
{
    public sealed record Verdict(string Case, string Layer, string Status, int Attempts, bool Unstable, string Detail);

    public sealed record Summary(TestPlan Plan, List<Observation> Results, List<Verdict> Cases, string[] Errors)
    {
        public int Expected => Cases.Count;
        public int Attempts => Results.Count;
        public string[] Unstable => Cases.Where(c => c.Unstable).Select(c => c.Case).ToArray();
        public string[] Missing => Cases.Where(c => c.Attempts == 0 && c.Status == "NOT_RUN").Select(c => c.Case).ToArray();
        public int Incomplete => Missing.Length;
        public Dictionary<string, int> Counts => CountStatuses(Cases);
        public object By => new
        {
            layer = Cases.GroupBy(c => c.Layer).ToDictionary(g => g.Key, CountStatuses),
            @case = Cases.ToDictionary(c => c.Case, c => CountStatuses([c])),
            target = Breakdown(Plan.Target, Cases),
            runtime_mc = Breakdown(Plan.RuntimeMc, Cases),
            loader_version = Breakdown(Plan.LoaderVersion, Cases),
            profile = Breakdown("minimal", Cases.Where(c => c.Layer != "L3")),
            server = Breakdown("forge", Cases.Where(c => c.Layer != "L2")),
            server_build = Breakdown(Plan.LoaderVersion, Cases.Where(c => c.Layer != "L2"))
        };
        public bool SelectedPassed => Errors.Length == 0 && Expected > 0 && Cases.All(c => c.Status is "PASS" or "N/A");
        public int ExitCode => SelectedPassed || (Plan.NoChanges && Errors.Length == 0) ? 0 : 1;

        private static Dictionary<string, int> CountStatuses(IEnumerable<Verdict> cases) =>
            cases.GroupBy(c => c.Status).ToDictionary(g => g.Key, g => g.Count());

        private static Dictionary<string, Dictionary<string, int>> Breakdown(string key, IEnumerable<Verdict> cases) =>
            cases.GroupBy(_ => key).ToDictionary(g => g.Key, CountStatuses);
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    /// <summary>Aggregate controller-verified observations. Only the exported copy is anonymised.</summary>
    public static int Write(string outputDir, TestPlan plan, IReadOnlyList<Observation> results)
    {
        var rendered = Render(plan, results);
        Directory.CreateDirectory(outputDir);
        File.WriteAllText(Path.Combine(outputDir, "report.json"), rendered.Json);
        File.WriteAllText(Path.Combine(outputDir, "report.md"), rendered.Markdown);
        return rendered.ExitCode;
    }

    public static (int ExitCode, string Json, string Markdown) Render(TestPlan plan, IReadOnlyList<Observation> results)
    {
        var summary = Summarize(plan, results);
        return (summary.ExitCode, JsonSerializer.Serialize(summary, Json), Markdown(summary));
    }

    public static Summary Summarize(TestPlan plan, IReadOnlyList<Observation> results)
    {
        var errors = new HashSet<string>();
        var attempts = plan.Cases.ToDictionary(c => c, _ => new SortedDictionary<int, Observation>());
        foreach (var row in results)
        {
            if (row?.Case is null || !attempts.TryGetValue(row.Case, out var history))
            {
                errors.Add("收到计划外的结果。");
                continue;
            }
            if (row.Attempt <= 0 || row.Status is not ("PASS" or "FAIL" or "BLOCKED" or "NOT_RUN" or "N/A" or "NO_STABLE"))
            {
                errors.Add($"{row.Case} 的尝试号或状态无效。");
                continue;
            }
            if (history.TryGetValue(row.Attempt, out var previous))
            {
                if (previous == row)
                {
                    errors.Add($"{row.Case} 第 {row.Attempt} 次尝试重复提交。");
                }
                else
                {
                    errors.Add($"{row.Case} 第 {row.Attempt} 次尝试收到冲突结果。");
                    history[row.Attempt] = new(row.Case, "FAIL", row.Attempt, "尝试记录冲突", "", "");
                }
                continue;
            }
            history.Add(row.Attempt, row);
        }

        var nodes = new Dictionary<string, string>();
        var runs = new Dictionary<string, string>();
        var exported = new List<Observation>();
        var verdicts = new List<Verdict>();
        var anchors = plan.Sessions.Where(s => s.Layer == "L2")
            .SelectMany(s => s.Cases.Skip(1).Select(c => (Case: c, Anchor: s.Cases[0])))
            .ToDictionary(p => p.Case, p => p.Anchor);
        foreach (var entry in plan.Entries)
        {
            var history = attempts[entry.Case];
            if (!entry.Implemented)
            {
                if (history.Count > 0) errors.Add($"{entry.Case} 没有可执行的驱动，不允许提交结果。");
                verdicts.Add(new(entry.Case, entry.Layer, entry.Exemption == null ? "BLOCKED" : "N/A",
                    0, false, entry.Exemption ?? "当前版本缺少该用例的执行驱动"));
                continue;
            }
            if (history.Count == 0)
            {
                verdicts.Add(new(entry.Case, entry.Layer, "NOT_RUN", 0, false,
                    entry.Implemented ? "未收到必测结果" : "尚未实现，未运行"));
                continue;
            }

            var failed = false;
            foreach (var attempt in history.Keys.ToArray())
            {
                var row = history[attempt];
                var required = entry.Requires ?? anchors.GetValueOrDefault(entry.Case);
                if (row.Status == "PASS" && !ValidSession(row, required, attempts, entry.Layer == "L2"))
                {
                    errors.Add($"{entry.Case} 第 {row.Attempt} 次尝试缺少有效会话或前置结果。");
                    row = history[attempt] = row with { Status = "FAIL", Detail = "缺少有效会话或前置结果" };
                }
                // Exemptions come exclusively from the fixed version catalogue.
                if (row.Status is "N/A" or "NO_STABLE")
                    errors.Add($"{entry.Case} 是必测项，计划未授予豁免。");
                failed |= row.Status == "FAIL";
                exported.Add(row with
                {
                    Node = row.Node == "local" ? "local" : Alias(nodes, row.Node, "node"),
                    RunId = row.RunId is not null && RunIdPattern().IsMatch(row.RunId)
                        ? row.RunId : Alias(runs, row.RunId, "run"),
                    Detail = PublicDetail(row)
                });
            }
            var last = exported[^1];
            var unstable = failed && last.Status == "PASS";
            verdicts.Add(new(entry.Case, entry.Layer, failed ? "FAIL" : last.Status, history.Count, unstable,
                unstable ? "重试通过，保留先前失败结论" :
                failed && last.Status != "FAIL" ? "先前尝试失败" : last.Detail));
        }
        foreach (var session in plan.Sessions)
        {
            var latest = session.Cases.Select(c => attempts[c].Values.LastOrDefault()).ToArray();
            if (latest.All(r => r?.Status == "PASS") && latest.Select(r => r!.Attempt).Distinct().Count() > 1)
                errors.Add($"会话 {session.Cases[0]} 的最新结果来自不同尝试。");
        }
        return new(plan, exported, verdicts, errors.Order(StringComparer.Ordinal).ToArray());
    }

    private static bool ValidSession(Observation row, string? requires,
        Dictionary<string, SortedDictionary<int, Observation>> attempts, bool client)
    {
        if (string.IsNullOrWhiteSpace(row.Node) || string.IsNullOrWhiteSpace(row.RunId)) return false;
        if (requires is null) return true;
        var prerequisite = attempts[requires];
        // A fresh network session can follow a completed server restart on another worker.
        if (requires == "S02") return prerequisite.Values.LastOrDefault()?.Status == "PASS";
        if (!prerequisite.TryGetValue(row.Attempt, out var other) || other.Node != row.Node) return false;
        // On client group failure the remaining checks may fall back to isolated JVMs.
        if (client && other.Status == "FAIL") return other.RunId != row.RunId;
        return other.Status == "PASS" && other.RunId == row.RunId;
    }

    [GeneratedRegex(@"\A[0-9]{8}-[0-9]{6}-[0-9a-f]{8}\z")]
    private static partial Regex RunIdPattern();

    private static string Alias(Dictionary<string, string> aliases, string? value, string prefix)
    {
        if (string.IsNullOrWhiteSpace(value)) return "—";
        if (!aliases.TryGetValue(value, out var alias))
            aliases[value] = alias = $"{prefix}-{aliases.Count + 1}";
        return alias;
    }

    // Free-form messages can include user paths, chat content and credentials. Export only known diagnostics.
    private static string PublicDetail(Observation row) => row switch
    {
        { Status: "PASS", Detail: "已核验版本、制品、主菜单帧和正常退出" } => row.Detail,
        { Status: "PASS" } => "验证通过",
        { Status: "NOT_RUN", Detail: "Worker 已停止本次任务" or "任务已取消" } => row.Detail,
        { Status: "NOT_RUN" } => "未运行",
        { Status: "N/A" or "NO_STABLE" } => "缺少计划豁免依据",
        { Detail: "尝试记录冲突" or "缺少有效会话或前置结果" or "节点暂停接单或未允许客户端测试" or "需要 Windows x64"
            or "节点未能准备或校验运行环境，请检查节点日志" or "游戏启动超时" or "客户端执行失败，请检查节点现场"
            or "驱动事件格式不合法" or "证据无法保存，请检查主节点存储空间与权限"
            or "恢复时原任务制品或依赖已变更，请创建新任务" or "执行节点已撤销，拒绝本轮回传"
            or "需要可用的交互式图形会话" or "节点的 Java 17 / Forge 依赖锁版本不匹配"
            or "文件与证据清单的摘要或大小不一致" or "缺少本次会话的发布制品或运行时版本证据"
            or "缺少主菜单帧或文件过大" or "需要单帧 PNG 主菜单截图" or "主菜单 PNG 像素数据不完整或损坏"
            or "主菜单帧完全透明或为纯色" or "未在游戏帧中检测到主菜单按钮" or "主菜单帧分辨率不符合要求"
            or "启动步骤缺失、重复、顺序错误或测试未正常完成" } => row.Detail,
        { Status: "BLOCKED" } => "执行受阻，请查看本机诊断",
        _ => "验证失败，请查看本机诊断"
    };

    private static string Markdown(Summary summary)
    {
        var plan = summary.Plan;
        var outcome = summary.SelectedPassed ? "所选用例全部通过" :
            summary.ExitCode == 0 ? "没有相关变更，未运行（NO_CHANGES）" : "未通过";
        var text = new StringBuilder()
            .AppendLine("# ChatImage 测试报告").AppendLine()
            .AppendLine($"**{outcome}**　退出码 {summary.ExitCode}").AppendLine()
            .AppendLine($"目标 {plan.Target} · Minecraft {plan.RuntimeMc} · Forge {plan.LoaderVersion} · Java {plan.Java}")
            .AppendLine().AppendLine($"模式 {plan.Mode} · 计划 {summary.Expected} 项 · 尝试 {summary.Attempts} 次 · 缺失 {summary.Incomplete} 项")
            .AppendLine().AppendLine("结论仅覆盖本次选定的用例。节点名和自由文本已脱敏。").AppendLine();
        foreach (var error in summary.Errors) text.AppendLine($"- {error}");
        if (plan.NoChanges) return text.ToString();
        text.AppendLine(string.Join(" · ", summary.Counts.Select(pair => $"{pair.Key} {pair.Value} 项")));
        text.AppendLine().AppendLine("## 用例结论").AppendLine()
            .AppendLine("| 用例 | 检查内容 | 结论 | 尝试次数 | 不稳定 | 说明 |")
            .AppendLine("| --- | --- | --- | ---: | --- | --- |");
        foreach (var (entry, item) in plan.Entries.Zip(summary.Cases))
            text.AppendLine($"| {item.Case} | {entry.Title} | {item.Status} | {item.Attempts} | {(item.Unstable ? "是" : "否")} | {item.Detail} |");
        if (summary.Results.Count > 0)
        {
            text.AppendLine().AppendLine("## 尝试记录").AppendLine()
                .AppendLine("| 用例 | 尝试号 | 节点 | 会话 | 结果 | 说明 |")
                .AppendLine("| --- | ---: | --- | --- | --- | --- |");
            foreach (var row in summary.Results)
                text.AppendLine($"| {row.Case} | {row.Attempt} | {row.Node} | {row.RunId} | {row.Status} | {row.Detail} |");
        }
        return text.ToString();
    }
}
