using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Runner.Minecraft;

internal sealed record ServerObservation(int Line, string Text);
internal sealed record ServerMessage(int Line, string Role, string Sha256);
internal sealed record ServerProof(string RunId, string Phase, string World, int Port, string Sha256, string Runtime,
    int Pid, ServerListener Listener, ServerVersion Version, string[] Classes, int? Marker, string? PreviousLevel,
    string SavedLevel, ServerObservation[] Events, ServerMessage[] Chat, int ExitCode, bool Released);

public static partial class ServerRuntime
{
    internal const string Java = "java version 17.0.12";
    internal const string Forge = "Forge mod loading, version 47.4.32, for MC 1.20.1 with MCP 20230612.114412";
    internal const string Offline = "**** SERVER IS RUNNING IN OFFLINE/INSECURE MODE!";
    internal const string Saved = "ThreadedAnvilChunkStorage: All dimensions are saved";
    internal const string Empty = "There are 0 of a max of 20 players online:";
    private static readonly string[] Types = ["io.github.kituin.chatimage.ChatImage",
        "io.github.kituin.chatimage.network.ChatImagePacket"];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict, AllowDuplicateProperties = false,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 6
    };

    internal static bool ValidId(string? id) => id != null && Regex.IsMatch(id, @"\A[0-9]{8}-[0-9]{6}-[0-9a-f]{8}\z");
    internal static bool ValidDigest(string? digest) => digest is { Length: 64 } && digest.All(char.IsAsciiHexDigitLower);
    internal static void Require([DoesNotReturnIf(false)] bool valid, string error)
    {
        if (!valid) throw new InvalidDataException(error);
    }

    internal static string[] ReadClasses(string path, string expectedJar)
    {
        var sources = new HashSet<string>();
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        while (reader.ReadLine() is { } line)
        {
            if (!line.Contains("] io.github.kituin.chatimage.", StringComparison.Ordinal)) continue;
            foreach (string type in Types)
            {
                var prefix = $"] {type} source: ";
                int at = line.IndexOf(prefix, StringComparison.Ordinal);
                if (at < 0) continue;
                string source = Uri.UnescapeDataString(line[(at + prefix.Length)..]).Replace('\\', '/');
                source = Regex.Replace(source, @"\A(?:union|file):/+", "");
                source = Regex.Replace(source, @"#[0-9]+!/\z", "");
                Require(source.Equals(expectedJar.Replace('\\', '/').TrimStart('/'), StringComparison.OrdinalIgnoreCase),
                    $"专服从非指定发布包加载了 {type}");
                sources.Add(type);
            }
        }
        Require(sources.SetEquals(Types), "专服未加载 ChatImage 或数据包注册类");
        return ExpectedClasses(false);
    }

    internal static string[] ExpectedClasses(bool legacy) =>
        Types.Select(type => $"{type} source: " + (legacy ? "modjar://chatimage" : $"mods/{ReleaseName}")).ToArray();

    // Java 8 reports Forge's mod identifier instead of a JAR path. Only the single-mod
    // 1.16.5 driver uses this parser, after rechecking its one installed JAR and digest.
    internal static string[] ReadLegacyClasses(string path)
    {
        var loaded = new HashSet<string>();
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        while (reader.ReadLine() is { } line)
        {
            if (!line.StartsWith("[Loaded io.github.kituin.chatimage.", StringComparison.Ordinal)) continue;
            foreach (var type in Types)
            {
                if (!line.StartsWith($"[Loaded {type} ", StringComparison.Ordinal)) continue;
                Require(line == $"[Loaded {type} from modjar://chatimage]", $"非预期模组加载了 {type}");
                loaded.Add(type);
            }
        }
        Require(loaded.SetEquals(Types), "专服未加载 ChatImage 或数据包注册类");
        return ExpectedClasses(true);
    }

    // No chat text, absolute paths or unrecognised log messages are exported.
    internal static ServerMessage? ReadChat(int line, string message)
    {
        var match = Regex.Match(message, @"\A(?:\[Not Secure\] )?<ChatImage([AB])> (.+)\z");
        return match.Success ? new ServerMessage(line, match.Groups[1].Value,
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(match.Groups[2].Value)))) : null;
    }

    internal static string[] Players(string text)
    {
        var match = Regex.Match(text, @"\AThere are ([012]) of a max of 20 players online:(?: (ChatImage[AB](?:, ChatImage[AB])?))?\z");
        Require(match.Success, "专服玩家清单格式异常，或存在未指定的玩家");
        string[] names = match.Groups[2].Success ? match.Groups[2].Value.Split(", ") : [];
        Require(names.Length == match.Groups[1].Value[0] - '0' && names.Distinct().Count() == names.Length,
            "专服在线人数与玩家列表不符");
        return names.Order(StringComparer.Ordinal).ToArray();
    }

    internal static void SaveProof(string directory, ServerProof proof)
    {
        string folder = Directory.CreateDirectory(Path.Combine(directory, "proof")).FullName;
        using var output = File.Open(Path.Combine(folder, $"server-{proof.Phase}.json"), FileMode.CreateNew);
        JsonSerializer.Serialize(output, proof, Json);
    }

    private static ServerProof ReadProof(string directory, string phase)
    {
        try
        {
            var folder = new DirectoryInfo(Path.Combine(directory, "proof"));
            var file = new FileInfo(Path.Combine(folder.FullName, $"server-{phase}.json"));
            Require(file.Exists && file.Length is > 0 and <= 128 * 1024 &&
                !folder.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                !file.Attributes.HasFlag(FileAttributes.ReparsePoint), $"缺少有效专服证据 {phase}");
            using var input = file.OpenRead();
            return JsonSerializer.Deserialize<ServerProof>(input, Json) ?? throw new InvalidDataException("专服证据为空");
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"专服证据损坏或不可读取 {phase}", error);
        }
    }

    public static void Verify(string evidenceDir, string sha256, string[] cases)
    {
        Require(cases is { Length: > 0 }, "缺少专服用例");
        VerifyCase(evidenceDir, sha256, cases, cases[^1]);
    }

    public static void VerifyCase(string evidenceDir, string sha256, string[] cases, string caseId)
    {
        string run = Path.GetFileName(Path.TrimEndingDirectorySeparator(evidenceDir));
        Require(ValidDigest(sha256) && ValidId(run) && cases is { Length: > 0 } && cases.Contains(caseId),
            "专服运行编号、摘要或用例无效");
        if (cases is ["S01"] or ["S01", "S02"])
        {
            var first = ReadProof(evidenceDir, "S01");
            CheckProof(first, run, sha256, "S01");
            if (caseId == "S01") return;
            var second = ReadProof(evidenceDir, "S02");
            CheckProof(second, run, sha256, "S02");
            Require(second.World == first.World && first.Port == second.Port && second.Marker == first.Marker &&
                second.PreviousLevel == first.SavedLevel, "重启时专服、世界文件或记分板标记改变");
            return;
        }
        Require(cases is ["R01"] or ["R02"] or ["R03"] or ["R05"] ||
            cases.All(id => id is "N01" or "N02" or "N03" or "N04" or "N05" or "N06"),
            "不支持的专服用例组合");
        var proof = ReadProof(evidenceDir, "network");
        CheckProof(proof, run, sha256, "network");
        var rosters = proof.Events[7..^3].Select(x => string.Concat(Players(x.Text).Select(p => p[^1]))).ToList();
        int online = rosters.IndexOf("AB");
        Require(online >= 0, "缺少双方同时在线的专服证据");
        if (caseId == "R03")
            Require(rosters.SequenceEqual(["AB", "A", "AB"]), "缺少仅 B 断线并再次入服的专服名单");
        if (caseId == "R05")
        {
            var next = ReadProof(evidenceDir, "network-restart");
            CheckProof(next, run, sha256, "network-restart");
            Require(next.World == proof.World && next.Port == proof.Port && next.PreviousLevel == proof.SavedLevel &&
                next.Events[7..^3] is [var joined] && Players(joined.Text).SequenceEqual(["ChatImageA", "ChatImageB"]),
                "专服重启后未重新加载原世界或两名玩家未重新入服");
        }
        if (caseId == "N06")
            Require(rosters.IndexOf("B", online + 1) > online, "缺少发送者退出后的专服玩家列表");
        if (caseId == "R01")
        {
            for (int i = 0; i < 2; i++)
            {
                int left = rosters.IndexOf("B", online + 1);
                Require(left > online, "缺少断线时的专服玩家列表");
                online = rosters.IndexOf("AB", left + 1);
                Require(online > left, "缺少重连后的专服玩家列表");
            }
        }
    }

    internal static void CheckStartup(IReadOnlyList<ServerObservation> events, int port, string world)
    {
        Require(events[0].Text == Java && events[1].Text == Forge &&
            events[2].Text == $"Starting Minecraft server on 127.0.0.1:{port}" && events[3].Text == Offline &&
            events[4].Text == $"Preparing level \"{world}\"" &&
            Regex.IsMatch(events[5].Text, "\\ADone \\([0-9]+\\.[0-9]+s\\)! For help, type \"help\"\\z"),
            "缺少运行环境、世界或启动就绪证据");
    }

    internal static void CheckProof(ServerProof proof, string run, string sha256, string phase, bool emptyServer = false)
    {
        Require(proof.RunId == run && proof.Sha256 == sha256 && proof.Phase == phase && proof.Runtime == LockSha256,
            "专服证据与当前尝试、成品或运行环境不匹配");
        Require(Regex.IsMatch(proof.World, @"\Aci-world-[a-f0-9]{12}\z") && proof.Pid > 0 && proof.Port is > 0 and <= 65535 &&
            proof.Listener == new ServerListener(proof.Pid, "127.0.0.1", proof.Port) &&
            proof.Version == new ServerVersion("1.20.1", 763), "端口归属、协议版本或世界名称不符");
        Require(proof.ExitCode == 0 && proof.Released && ValidDigest(proof.SavedLevel) &&
            (phase is "S02" or "network-restart" ? ValidDigest(proof.PreviousLevel) : proof.PreviousLevel == null), "未正常停服或保存世界");
        if (emptyServer) Require(proof.Classes.Length == 0, "降级专服不应加载模组");
        else Require(proof.Classes.SequenceEqual(Types.Select(type => $"{type} source: mods/{ReleaseName}")),
            "缺少发布包类加载证据");

        var events = proof.Events;
        Require(events.Length is >= 10 and <= 256 && events.All(item => item != null && item.Line > 0) &&
            events.Zip(events.Skip(1)).All(pair => pair.First.Line < pair.Second.Line), "专服事件缺失、乱序或重复");
        CheckStartup(events, proof.Port, proof.World);
        Require(events[6].Text == Empty, "缺少专服空玩家列表");
        Require(events[^3].Text == "Stopping server" && events[^2].Text == "Saving worlds" && events[^1].Text == Saved,
            "缺少正常停服和保存世界的日志");
        if (phase is "network" or "network-restart")
        {
            Require(proof.Marker == null && proof.Chat.Length <= 128, "联机专服事件异常");
            int line = events[6].Line;
            foreach (var message in proof.Chat)
            {
                Require(message != null && message.Role is "A" or "B" && ValidDigest(message.Sha256) &&
                    message.Line > line && message.Line < events[^3].Line &&
                    events.All(e => e.Line != message.Line), "专服聊天事件顺序或摘要异常");
                line = message.Line;
            }
            return;
        }
        Require(proof.Chat.Length == 0 && proof.Marker is >= 1 and <= (1 << 30), "世界标记无效");
        string read = $"Probe has {proof.Marker} [ci_world]";
        string[] expected = phase == "S01"
            ? ["Created new objective [ci_world]", $"Set [ci_world] for Probe to {proof.Marker}", read]
            : [read];
        Require(events[7..^3].Select(e => e.Text).SequenceEqual(expected), "未按顺序写入或读回专服记分板标记");
    }
}
