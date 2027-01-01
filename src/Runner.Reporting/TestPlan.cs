namespace Runner.Reporting;

public sealed record PlannedCase(string Case, string Title, string Layer, string? Requires = null,
    bool Implemented = true, string? Exemption = null);

public sealed record TestSession(string Layer, IReadOnlyList<string> Cases, string? Requires,
    int GraphicsSlots, int ServerSlots);

public sealed class TestPlan
{
    public string Target => "forge-1.20";
    public string RuntimeMc => "1.20.1";
    public string LoaderVersion => "47.4.32";
    public int Java => 17;
    public string Mode { get; }
    public string Selection { get; }
    public string[] Cases => Entries.Select(c => c.Case).ToArray();
    public IReadOnlyList<PlannedCase> Entries { get; }
    public IReadOnlyList<TestSession> Sessions { get; }
    public string[] Unimplemented => Entries.Where(c => !c.Implemented && c.Exemption == null).Select(c => c.Case).ToArray();
    public string[] Exempt => Entries.Where(c => c.Exemption != null).Select(c => c.Case).ToArray();
    public bool NoChanges => Entries.Count == 0;

    internal TestPlan(string mode, string selection, PlannedCase[] entries)
    {
        Mode = mode;
        Selection = selection;
        Entries = Array.AsReadOnly(entries);
        Sessions = entries.Where(c => c.Implemented).GroupBy(c => c.Case switch
        {
            "boot" or "world" or "chat" or "commands" when mode != "release" => "client",
            "media" or "gif" when mode != "release" => "preview",
            "S01" or "S02" => "server",
            _ when c.Case.StartsWith('N') => "network",
            _ => c.Case
        }).Select(group =>
        {
            var layer = group.First().Layer;
            var cases = group.Select(c => c.Case).ToList().AsReadOnly();
            return new TestSession(layer, cases, group.First().Requires,
                layer switch { "L2" => 1, "L3" => 0, _ => 2 }, layer == "L2" ? 0 : 1);
        }).ToList().AsReadOnly();
    }
}

public static partial class Reports
{
    // Keep the release table in file order. Exempt rows have no executable session on this target.
    private static readonly PlannedCase[] ReleaseCatalogue =
    [
        new("boot", "验证发布包启动和主菜单渲染", "L2"),
        new("world", "创建单人世界并打开聊天栏", "L2"),
        new("chat", "发送普通消息并继续输入", "L2"),
        new("commands", "验证帮助和两种发图命令", "L2"),
        new("media", "悬浮静态图片并检查预览", "L2"),
        new("gif", "检查两种 GIF 的连续播放", "L2"),
        new("parse", "多图与不同消息格式解析", "L2"),
        new("confirm", "图片显示前的取消和确认", "L2"),
        new("layout", "界面缩放与边缘预览", "L2"),
        new("drop", "拖入包含特殊字符的文件路径", "L2"),
        new("paste-text", "粘贴文本", "L2"),
        new("paste-image", "粘贴图片和文件列表", "L2"),
        new("draft", "附件草稿和补全", "L2"),
        new("preview", "旧版聊天预览", "L2", Implemented: false, Exemption: "1.20.1 没有旧版聊天预览"),
        new("attachment", "清空缓存后重新下载附件", "L2"),
        new("multi", "多图和部分上传失败", "L2"),
        new("cancel", "上传期间取消", "L2"),
        new("history", "从磁盘恢复历史图片", "L2"),
        new("settings", "重启后读取已保存设置", "L2"),
        new("reload", "重载配置后重新悬浮", "L2"),
        new("recovery", "损坏资源与错误响应后的恢复", "L2"),
        new("rejoin", "重进和切换世界", "L2"),
        new("S01", "启动专服并写入世界标记", "L3"),
        new("S02", "重启专服并读回世界标记", "L3", "S01"),
        new("N01", "双端同时入服并互发消息", "L4", "S02"),
        new("N02", "玩家 A 提交 PNG 和 GIF", "L4", "N01"),
        new("N03", "玩家 B 首次悬浮并下载附件", "L4", "N02"),
        new("N04", "玩家 B 播放并再次预览", "L4", "N03"),
        new("N05", "玩家 B 向玩家 A 反向发图", "L4", "N04"),
        new("N06", "发送者离线后首次下载和播放", "L4", "N05"),
        new("R01", "在两处上传断点重连并重新发送", "L4", "S02"),
        new("R02", "并发发送同名不同内容", "L4", "S02"),
        new("R03", "单端 RAW 重连", "L4", "S02"),
        new("R04", "不兼容时的附件降级", "L4", "S02"),
        new("R05", "下载时专服重启", "L4", "S02"),
        new("R06", "已过期引用的缓存行为", "L4", "S02"),
        new("R07", "磁盘写入失败后恢复", "L4", "S02"),
        new("R08", "混合服插件透传", "L4", "S02", false, "Forge 专服不提供混合服插件")
    ];

    private static readonly PlannedCase[] Catalogue = ReleaseCatalogue.Where(c => c.Implemented).ToArray();

    public static TestPlan Plan(string mode, string[] cases) => Plan(mode, cases, null);

    /// <summary>
    /// Accept repository-relative paths from the controller without inspecting the checkout.
    /// A missing change set uses the boot baseline. An empty change set selects no work.
    /// </summary>
    public static TestPlan Plan(string mode, string[] cases, IEnumerable<string>? changedPaths)
    {
        ArgumentNullException.ThrowIfNull(cases);
        if (mode is not ("fast" or "full" or "release"))
            throw new ArgumentException("测试模式须为 fast、full 或 release。", nameof(mode));

        if (mode == "release" && cases.Length == 0)
            return new TestPlan(mode, "catalogue", ReleaseCatalogue);
        var selected = new HashSet<string>(cases, StringComparer.Ordinal);
        var selection = "explicit";
        if (selected.Count == 0)
        {
            if (mode != "fast")
            {
                selection = "catalogue";
                selected.UnionWith(Catalogue.Select(c => c.Case));
            }
            else if (changedPaths is null)
            {
                selection = "boot";
                selected.Add("boot");
            }
            else
            {
                selection = "changes";
                foreach (var path in changedPaths)
                    selected.UnionWith(AffectedCases(path));
            }
        }
        else if (selected.Except(Catalogue.Select(c => c.Case)).Any())
        {
            throw new ArgumentException("包含未登记的 Forge 1.20.1 用例。", nameof(cases));
        }

        // Prerequisites always precede their dependants in the catalogue.
        foreach (var entry in Catalogue.Reverse())
            if (entry.Requires is not null && selected.Contains(entry.Case))
                selected.Add(entry.Requires);
        return new TestPlan(mode, selection, Catalogue.Where(c => selected.Contains(c.Case)).ToArray());
    }
}
