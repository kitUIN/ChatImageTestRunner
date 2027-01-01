using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Runner.Core;

public static class Protocol
{
    public const string Target = "forge-1.20/1.20.1/47.4.32/java17/win-x64/boot";
    public const string SessionTarget = "forge-1.20/1.20.1/47.4.32/java17/win-x64/session-v1";
    public const int MemoryMb = 3072;
    public const int LeaseSeconds = 60;

    // A version mismatch is safer than ignoring command-like or unknown fields.
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12, PropertyNameCaseInsensitive = false,
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    public static string Encode<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static T Decode<T>(string value) =>
        JsonSerializer.Deserialize<T>(value, Json) ?? throw new InvalidDataException("缺少消息正文");

    public static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static string Digest<T>(T value) => Hash(JsonSerializer.SerializeToUtf8Bytes(value, Json));
    public static bool IsSha(string? s) => s is { Length: 64 } && s.All(char.IsAsciiHexDigitLower);
    public static string RunId() => DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-", System.Globalization.CultureInfo.InvariantCulture)
        + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
}

public sealed record Artifact(string Sha256, long Size)
{
    public void Validate()
    {
        if (!Protocol.IsSha(Sha256) || Size is <= 0 or > 128 * 1024 * 1024)
            throw new InvalidDataException("制品摘要或大小不合法");
    }
}

public sealed record BootPlan(string Target, string RuntimeSha256, Artifact Release, Artifact Driver, string CoreSha256,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Session = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? BatchId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ServerLock = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RequireBookChecks = false)
{
    [JsonIgnore] public string[] Cases => (Session ?? "boot").Split(',');
    [JsonIgnore] public bool IsNetwork => Session is "R01" or "R02" or "R03" or "R04" or "R05" or "R06" or "R07" || Session?.StartsWith('N') == true;
    [JsonIgnore] public bool IsServer => Session?.StartsWith('S') == true;
    [JsonIgnore] public bool NeedsServer => IsNetwork || IsServer;

    public void Validate(string expectedRuntime)
    {
        if (Target != (Session == null ? Protocol.Target : Protocol.SessionTarget) ||
            BatchId != null && !Guid.TryParseExact(BatchId, "N", out _) ||
            Session != null && !ValidSession(Session) ||
            RequireBookChecks && !Cases.Contains("chat") ||
            (NeedsServer ? !Protocol.IsSha(ServerLock) : ServerLock != null) ||
            RuntimeSha256 != expectedRuntime || !Protocol.IsSha(CoreSha256)
            || Release is null || Driver is null || Release == Driver)
            throw new InvalidDataException("计划与本机支持的版本、依赖或制品不符");
        Release.Validate();
        Driver.Validate();
    }

    private static bool ValidSession(string selection)
    {
        if (selection.Length is 0 or > 48) return false;
        if (selection is "history" or "attachment" or "S01" or "S01,S02"
            or "parse" or "confirm" or "layout" or "drop" or "paste-text" or "paste-image" or "draft"
            or "multi" or "cancel" or "settings" or "reload" or "recovery" or "rejoin"
            or "R01" or "R02" or "R03" or "R04" or "R05" or "R06" or "R07") return true;
        var cases = selection.Split(',');
        if (cases.Length > 6 || cases.Distinct().Count() != cases.Length) return false;
        if (cases[0] == "N01") return cases.SequenceEqual(
            new[] { "N01", "N02", "N03", "N04", "N05", "N06" }.Take(cases.Length));
        string[] group = cases[0] is "media" or "gif" ? ["media", "gif"] : ["boot", "world", "chat", "commands"];
        return cases.SequenceEqual(group.Where(cases.Contains));
    }
}

public sealed record Assignment(string JobId, string Node, string RunId, int Attempt, BootPlan Plan, string PlanId)
{
    public void Validate(string node, string runtimeSha256)
    {
        if (Node != node || !Guid.TryParseExact(JobId, "N", out _) || Attempt < 1 || Plan is null
            || RunId is null || !Regex.IsMatch(RunId, @"\A[0-9]{8}-[0-9]{6}-[0-9a-f]{8}\z")
            || Protocol.Digest(Plan) != PlanId)
            throw new InvalidDataException("任务身份或计划校验失败");
        Plan.Validate(runtimeSha256);
    }
}

public sealed record Capacity(bool WindowsX64, bool Graphics, bool AllowBoot, long FreeMb, long DiskMb,
    string RuntimeSha256, long RequiredDiskMb, bool AllowServer = false, bool AllowNetwork = false,
    bool Eula = false, string? ServerLock = null, int GraphicsSlots = 1, int ServerSlots = 0)
{
    public string? Missing(BootPlan plan)
    {
        if (!plan.NeedsServer) return Missing(plan.RuntimeSha256);
        if (!WindowsX64 || RuntimeSha256 != plan.RuntimeSha256 || ServerLock != plan.ServerLock)
            return "专服运行环境或依赖锁不匹配";
        if (!Eula) return "当前节点未确认 Minecraft 专用服 EULA";
        if (plan.IsNetwork ? !AllowNetwork : !AllowServer) return "节点未允许所选专服或联机任务";
        if (ServerSlots < 1 || plan.IsNetwork && (!Graphics || GraphicsSlots < 2))
            return "需要同一节点的专服槽和所需图形槽";
        int required = plan.IsNetwork ? 5632 : 2048;
        if (FreeMb < required) return $"可用内存 {FreeMb} MB，至少需要 {required} MB";
        if (DiskMb < Math.Max(plan.IsNetwork ? 4096 : 2048, RequiredDiskMb)) return "专服实例磁盘空间不足";
        return null;
    }
    public string? Missing(string requiredRuntime)
    {
        if (!AllowBoot) return "节点暂停接单或未允许客户端测试";
        if (!WindowsX64) return "需要 Windows x64";
        if (!Graphics || GraphicsSlots < 1) return "需要可用的交互式图形会话";
        if (RuntimeSha256 != requiredRuntime) return "节点的 Java 17 / Forge 依赖锁版本不匹配";
        if (FreeMb < Protocol.MemoryMb) return $"可用内存 {FreeMb} MB，至少需要 {Protocol.MemoryMb} MB";
        if (DiskMb < Math.Max(512, RequiredDiskMb)) return $"可用磁盘 {DiskMb} MB，不足以准备实例";
        return null;
    }
}

public sealed record BootResult(Assignment Task, int ExitCode, string Log, byte[] Frame, string LogSha256,
    string FrameSha256, string? Failure = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Artifact? Bundle = null)
{
    public static BootResult Create(Assignment task, int exit, string log, byte[] frame, string? failure = null) =>
        new(task, exit, log, frame, Protocol.Hash(Encoding.UTF8.GetBytes(log)), Protocol.Hash(frame), failure);

    public void CheckFiles()
    {
        if (Log is null || Frame is null || Frame.Length > 2 * 1024 * 1024 || Log.Length > 65536
            || Protocol.Hash(Frame) != FrameSha256 || Protocol.Hash(Encoding.UTF8.GetBytes(Log)) != LogSha256)
            throw new InvalidDataException("文件与证据清单的摘要或大小不一致");
    }
}

public sealed record Request(string Action, Capacity? Capacity = null, Assignment? Task = null,
    string? Step = null, BootResult? Result = null);

public sealed record Reply(string Action, Assignment? Task = null, string? Reason = null);

public interface IWorkSource
{
    Task<Reply> ExchangeAsync(Request request, CancellationToken ct);
    Task<Stream> OpenAsync(string sha256, long offset, CancellationToken ct);
    Task UploadAsync(Assignment task, Artifact file, string path, CancellationToken ct) =>
        throw new NotSupportedException("节点不支持证据包");
}
