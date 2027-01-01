using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using static Runner.Build.ForgeArtifacts;

namespace Runner.Build;

/// <summary>Local release inspection. Does not select a game driver or change the Worker trust policy.</summary>
public sealed record ReleaseTarget(string Target, string Loader, string Minecraft, string Packaging,
    string Sha256, [property: JsonIgnore] string Path);

public sealed record InspectionError(string Target, string Error);
public sealed record InspectionReport(IReadOnlyList<ReleaseTarget> Results, IReadOnlyList<InspectionError> Errors)
{
    public string Scope => "packaging";
    public int Passed => Results.Count;
    public int Failed => Errors.Count;
}

public sealed class ReleaseCatalog
{
    private const string Core = "io/github/kituin/ChatImageCode/";
    private const string Mod = "io/github/kituin/chatimage/";
    private const string JarJar = "META-INF/jarjar/metadata.json";
    private readonly string directory, version, code;
    private readonly JsonElement targets;
    public IEnumerable<string> Targets => targets.EnumerateObject().Select(t => t.Name).Order(StringComparer.Ordinal);
    public string ReleaseVersion => version;

    public ReleaseTarget InspectJar(string fileName)
    {
        var matches = targets.EnumerateObject().Where(t =>
            Path.GetFileName(t.Value.GetProperty("file").GetString()) == fileName).ToArray();
        Require(matches.Length == 1, $"清单中没有唯一匹配的成品 {fileName}");
        return Inspect(matches[0].Name);
    }

    public ReleaseCatalog(string manifest)
    {
        var path = Path.GetFullPath(manifest);
        NoLink(path);
        Require(new FileInfo(path).Length is > 0 and <= 4 * 1024 * 1024, "发行清单大小无效");
        var root = Json(File.ReadAllBytes(path));
        version = root.GetProperty("version").GetString() ?? "";
        code = root.GetProperty("code_version").GetString() ?? "";
        static bool Valid(string s) => Regex.IsMatch(s, @"\A[0-9]+(?:\.[0-9]+)+(?:[.-][a-zA-Z0-9_]+)*\z");
        Require(root.GetProperty("protocol").GetInt32() == 2 && Valid(version) && Valid(code), "发行版本或协议不匹配");
        targets = root.GetProperty("targets");
        Require(targets.ValueKind == JsonValueKind.Object && targets.EnumerateObject().Any(), "发行清单中没有目标");
        directory = Path.Combine(Path.GetDirectoryName(path)!, version);
        NoLink(directory);
    }

    public InspectionReport Check(string? selected = null, CancellationToken ct = default)
    {
        var results = new List<ReleaseTarget>();
        var errors = new List<InspectionError>();
        foreach (var target in selected == null ? Targets : new[] { selected })
        {
            ct.ThrowIfCancellationRequested();
            try { results.Add(Inspect(target)); }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
                or KeyNotFoundException or ArgumentException or FormatException or OverflowException or UnauthorizedAccessException)
            {
                errors.Add(new(target, error.Message));
            }
        }
        return new(results, errors);
    }

    public ReleaseTarget Inspect(string target)
    {
        var id = Regex.Match(target, @"\A(fabric|forge|neoforge|bukkit)-(\d+\.\d+(?:\.\d+)?)\z");
        Require(id.Success && targets.TryGetProperty(target, out _), $"清单中没有合法目标 {target}");
        string loader = id.Groups[1].Value;
        string mc = target == "forge-1.20" ? "1.20.1" : id.Groups[2].Value;
        var entry = targets.GetProperty(target);
        string file = $"ChatImage-{version}+{mc}+{loader}.jar";
        Require(entry.GetProperty("minecraft").GetString() == mc &&
                entry.GetProperty("file").GetString() == $"{loader}/{file}" &&
                Regex.IsMatch(entry.GetProperty("input_sha256").GetString() ?? "", @"\A[a-f0-9]{64}\z"),
                $"{target} 文件名、输入摘要或游戏版本不匹配");
        string path = Path.Combine(directory, file);
        NoLink(path);
        Require(new FileInfo(path).Length is > 0 and <= 128 * 1024 * 1024, $"{target} 成品大小无效");
        var bytes = File.ReadAllBytes(path);
        string sha = Hash(bytes);
        Require(entry.GetProperty("sha256").GetString() == sha, $"{target} SHA-256 与清单不一致");
        using var jar = Open(bytes);
        string packaging = CheckLayout(jar, loader, System.Version.Parse(mc), code);
        return new(target, loader, mc, packaging, sha, path);
    }

    internal static string CheckLayout(ZipArchive jar, string loader, Version mc, string code)
    {
        var files = Files(jar);
        bool expanded = loader == "bukkit" || (loader == "forge" && mc <= new Version(1, 19)) ||
                        (loader == "neoforge" && mc.Major == 26);
        bool fabric = loader == "fabric";
        string entry = loader == "bukkit" ? "bukkit/ChatImagePlugin" : "ChatImage";
        Require(!files.Any(n => n.StartsWith("chatimage/tests/", StringComparison.Ordinal)), "发行包混入测试驱动");
        CheckClass(jar, Mod + entry);
        if (fabric)
            Require(Json(Read(jar, "fabric.mod.json")).GetProperty("id").GetString() == "chatimage", "Fabric mod id 错误");
        else if (loader == "bukkit")
            Require(Encoding.UTF8.GetString(Read(jar, "plugin.yml")).Contains("main: io.github.kituin.chatimage.bukkit.ChatImagePlugin"),
                "Bukkit 插件入口错误");
        else
        {
            string toml = loader == "neoforge" && mc >= new Version(1, 20, 5)
                ? "META-INF/neoforge.mods.toml" : "META-INF/mods.toml";
            Require(Regex.IsMatch(Encoding.UTF8.GetString(Read(jar, toml)), "(?m)^modId\\s*=\\s*\"chatimage\""), "mod id 错误");
        }
        string expected = (fabric ? "META-INF/jars/" : "META-INF/jarjar/") + $"ChatImageCode-{code}.jar";
        foreach (var file in files.Where(n => n.EndsWith(".jar", StringComparison.OrdinalIgnoreCase)))
        {
            if (!expanded && file == expected) continue;
            using var other = Open(Read(jar, file));
            Require(!file.Contains("ChatImageCode", StringComparison.OrdinalIgnoreCase) &&
                    !Files(other).Any(IsCore), expanded ? "此版本必须直接合入 ChatImageCode，发现内嵌核心库" : "出现额外内嵌核心库");
        }
        if (expanded)
        {
            Require(loader != "forge" || !files.Contains(JarJar), "旧版 Forge 不能依赖 JarJar");
            CheckCore(jar, files);
            return "expanded";
        }

        Require(!files.Any(IsCore), "外层 JAR 含有重复的核心类");
        var jars = Json(Read(jar, fabric ? "fabric.mod.json" : JarJar)).GetProperty("jars").EnumerateArray();
        if (fabric)
            Require(jars.Count(e => e.GetProperty("file").GetString() == expected) == 1, "Fabric 未唯一声明内嵌核心");
        else
        {
            var matches = jars.Where(e => e.GetProperty("path").GetString() == expected ||
                e.GetProperty("identifier").GetProperty("artifact").GetString() == "ChatImageCode").ToArray();
            Require(matches.Length == 1 && matches[0].GetProperty("path").GetString() == expected &&
                    matches[0].GetProperty("identifier").GetProperty("group").GetString() == "io.github.kituin" &&
                    matches[0].GetProperty("identifier").GetProperty("artifact").GetString() == "ChatImageCode" &&
                    matches[0].GetProperty("version").GetProperty("artifactVersion").GetString() == code,
                "JarJar 核心声明缺失、重复或版本错误");
        }
        using var library = Open(Read(jar, expected));
        CheckCore(library, Files(library));
        return "nested";
    }

    private static bool IsCore(string name) => name.StartsWith(Core, StringComparison.Ordinal) ||
                                               name.StartsWith("chatimage/okhttp3/", StringComparison.Ordinal);

    private static void CheckCore(ZipArchive jar, HashSet<string> names)
    {
        Require(names.Any(n => n.StartsWith("chatimage/okhttp3/")) &&
                !names.Any(n => n.StartsWith("chatimage/tests/")), "核心依赖缺失或混入测试驱动");
        foreach (string name in new[] { "IChatImageCodeLogger", "MessageParser", "protocol/V2", "protocol/Frame" })
            CheckClass(jar, Core + name);
    }

    private static void CheckClass(ZipArchive jar, string name)
    {
        byte[] body = Read(jar, name + ".class");
        Require(body is [0xca, 0xfe, 0xba, 0xbe, ..] && body.AsSpan().IndexOf(Encoding.UTF8.GetBytes(name)) >= 0,
            $"无效的类 {name}");
    }
}
