using System.Text.RegularExpressions;

namespace Runner.Services.Compatibility;

internal static class MatrixFailure
{
    private static readonly (string Category, string Code, string Pattern)[] Rules =
    [
        ("RESOURCE_LIMIT","sampling", @"sampling_gaps|sampling gap|采样间隔|sample gap"),
        ("RESOURCE_LIMIT","memory", @"OutOfMemory|GC overhead|内存|paging file|交换文件"),
        ("RESOURCE_LIMIT","disk", @"磁盘空间|disk full|disk space|0x80070070"),
        ("NETWORK_FAILURE","lease", @"租约到期|节点已撤销|HttpRequestException|WebSocketException|连接中断"),
        ("ENVIRONMENT_FAILURE","port", @"port conflict|Address already in use|端口冲突|BindException"),
        ("ENVIRONMENT_FAILURE","path", @"PathTooLong|WinError 206|最长路径|文件名或扩展名太长"),
        ("ENVIRONMENT_FAILURE","library", @"fmlcore|missing module|NoClassDefFoundError|缺少运行库|library missing|missing classpath|FileNotFound|ModuleNotFound|版本不符|JDK version|pack\.mcmeta"),
        ("ENVIRONMENT_FAILURE","cache", @"资源库|副本校验|环境清单|下载提前|SHA-256 校验失败"),
        ("INFRASTRUCTURE_FAILURE","proof", @"主节点拒绝|归档证据|原始收据|证据包|无效回传|unknown return"),
        ("DRIVER_FAILURE","observer", @"driver:|observer|观察器|SyntaxError|NameError|ImportError|TypeError|KeyError|AttributeError"),
        ("PRODUCT_FAILURE","transfer", @"Old upload submitted chat|Old upload|Local URI|Duplicate .*CHAT_SENT|GET before first permitted|V2 插件未正常|V2 channel registration|ChatImage.*NoSuchMethodError"),
        ("INCONCLUSIVE","frames", @"possible_stall|frames|frame or playback|preview|透明度|画面|像素"),
        ("DRIVER_FAILURE","exit", @"兼容驱动退出码|驱动超时|AssertionError|exited early"),
        ("ENVIRONMENT_FAILURE","boot", @"提前退出|启动失败|启动超时|加载器"),
        ("INFRASTRUCTURE_FAILURE","timeout", @"超过运行时限|TimeoutException"),
    ];

    internal static (string? Category, string? Cause) Classify(string status, string text)
    {
        if (status == "PASS") return (null,null);
        if (status == "CANCELLED") return ("CANCELLED","cancelled");
        if (status == "BLOCKED") return ("BLOCKED","prerequisite");
        foreach (var rule in Rules)
            if (Regex.IsMatch(text, rule.Pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)))
                return (rule.Category, rule.Code);
        return status == "PARTIAL" ? ("INCONCLUSIVE","partial") : ("INCONCLUSIVE","unknown");
    }

    internal static bool Framework(string? category) =>
        category is "INFRASTRUCTURE_FAILURE" or "DRIVER_FAILURE" or "INCONCLUSIVE";

    public static string Suggest(string? category) => category switch
    {
        "PRODUCT_FAILURE" => "核对成品、频道与传输事件，再修复产品",
        "ENVIRONMENT_FAILURE" => "检查资源锁、安装及 Java 启动诊断",
        "NETWORK_FAILURE" => "检查节点连接、租约与本机证书",
        "RESOURCE_LIMIT" => "降低并发，释放内存、磁盘或图形资源",
        "DRIVER_FAILURE" => "检查驱动堆栈和观察器版本",
        "INFRASTRUCTURE_FAILURE" => "检查控制器、证据归档和持久化",
        "CANCELLED" => "确认是否继续此批次",
        "BLOCKED" => "检查前置、授权和节点能力",
        _ => "复核原始日志、传输与帧，暂不归因产品"
    };
}
