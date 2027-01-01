using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static Runner.Minecraft.ServerRuntime;

namespace Runner.Minecraft;

/// <summary>Offline hybrid loaders whose version banner, status protocol and observer are pinned together.</summary>
public sealed class HybridCore
{
    private sealed record Profile(string Server, string Minecraft, string Build, string Platform,
        string Header, string StatusName, Dictionary<string, string> Files, string Libraries);
    private static readonly Profile[] Profiles = Load("hybrid.lock.json");
    private static readonly Profile[] PluginProfiles = Load("arclight-plugin.lock.json");
    private readonly Profile profile;
    private readonly string release;

    private HybridCore(Profile profile, string release) => (this.profile, this.release) = (profile, release);

    private static Profile[] Load(string resource)
    {
        using var file = typeof(HybridCore).Assembly.GetManifestResourceStream(typeof(HybridCore), resource)!;
        return JsonSerializer.Deserialize<Dictionary<string, Profile>>(file, JsonSerializerOptions.Web)!.Values.ToArray();
    }

    public static bool Supports(string server, string minecraft, string build, string platform) =>
        Match(server, minecraft, build, platform, "") != null;

    // Older Arclight Forge mod-only and dual receipts were class-based. Keep them
    // replayable while enabling the pinned Bukkit observer on plugin-only starts.
    public static HybridCore? Plugin(string server, string minecraft, string build, string platform, string release) =>
        Match(server, minecraft, build, platform, release) ??
        (PluginProfiles.SingleOrDefault(p => p.Server == server && p.Minecraft == minecraft &&
            p.Build == build && p.Platform == platform) is { } profile ? new(profile, release) : null);

    public static HybridCore? Match(string server, string minecraft, string build, string platform, string release) =>
        Profiles.SingleOrDefault(p => p.Server == server && p.Minecraft == minecraft &&
            p.Build == build && p.Platform == platform) is { } profile ? new(profile, release) : null;

    public string Loader => profile.Platform.Split(' ')[0].ToLowerInvariant();
    public string LoaderVersion => profile.Platform.Split(' ')[1];
    public string Header => profile.Header;
    public string CoreSha256 => profile.Files["server.jar"];
    internal string StatusName => profile.StatusName;
    internal bool Matches(LocalServerProbe probe) => probe.Loader == Loader && probe.LoaderVersion == LoaderVersion &&
        probe.Minecraft == profile.Minecraft && probe.Arclight == (profile.Server == "Arclight") && release.Length > 0;

    internal static string StagedPath(string name) => name switch
    {
        "HyObserver.jar" => "plugins/HyObserver.jar",
        "fabric-api.jar" => "mods/fabric-api.jar",
        _ => name
    };

    internal IEnumerable<string> Files(bool pluginOnly) =>
        profile.Files.Keys.Where(name => !pluginOnly || name != "fabric-api.jar");

    internal void CheckFiles(string directory, bool staged, bool dual, bool pluginOnly, IncrementalHash? fingerprint = null,
        string? observerSource = null)
    {
        foreach (var file in Files(pluginOnly))
        {
            var digest = profile.Files[file];
            var path = new FileInfo(!staged && file == "HyObserver.jar" && observerSource != null
                ? observerSource : Path.Combine(directory, staged ? StagedPath(file) : file));
            Require(path.Exists && !path.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                !path.Directory!.Attributes.HasFlag(FileAttributes.ReparsePoint) && Hash(path.FullName) == digest,
                $"混合服依赖缺失或摘要不匹配 {file}");
            fingerprint?.AppendData(Encoding.UTF8.GetBytes(file + "\0" + digest));
        }
        if (staged)
            Require(Directory.GetFiles(Path.Combine(directory, "plugins"), "*.jar").Length == (dual || pluginOnly ? 2 : 1),
                "混合服插件目录含意外 JAR");
    }

    // Only the input tree is pinned. A first launch may extract additional vanilla libraries.
    internal string CheckLibraries(string directory, CancellationToken ct)
    {
        var paths = new SortedDictionary<string, string>(StringComparer.Ordinal);
        void Visit(DirectoryInfo folder)
        {
            Require(folder.Exists && !folder.Attributes.HasFlag(FileAttributes.ReparsePoint), "混合服依赖目录缺失或含链接");
            foreach (var file in folder.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                Require(!file.Attributes.HasFlag(FileAttributes.ReparsePoint), "混合服依赖中不允许链接");
                if (file is DirectoryInfo child) Visit(child);
                else paths.Add(Path.GetRelativePath(directory, file.FullName).Replace('\\', '/'), Hash(file.FullName));
            }
        }
        Visit(new DirectoryInfo(Path.Combine(directory, "libraries")));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, sha) in paths) hash.AppendData(Encoding.UTF8.GetBytes(name + "\0" + sha));
        Require(Convert.ToHexStringLower(hash.GetHashAndReset()) == profile.Libraries, "混合服运行库与内置锁不一致");
        return profile.Libraries;
    }

    internal static string ReadWorldId(string level)
    {
        var file = new FileInfo(Path.Combine(Path.GetDirectoryName(level)!, "uid.dat"));
        Require(file.Exists && file.Length == 16 && !file.Attributes.HasFlag(FileAttributes.ReparsePoint),
            "混合服缺少世界 uid.dat");
        var world = new Guid(File.ReadAllBytes(file.FullName), bigEndian: true);
        Require(world != Guid.Empty, "混合服世界 UUID 无效");
        return world.ToString();
    }

    internal sealed record Observation(string Header, string CoreHash, string ObserverHash, string Query, string Stop,
        string? Initial = null, string? Enabled = null, string? BeforeDisable = null);

    internal Observation Expected(bool dual, bool pluginOnly = false, bool retained = false)
    {
        if (pluginOnly)
        {
            string Phase(string stage, bool active, bool residual = false) =>
                $"HYEVIDENCE stage={stage} plugin={release}/" + (active ?
                    "true mod=false ownIn=1 ownOut=true allIn=1 allOut=true" :
                    "false mod=false ownIn=0 ownOut=false allIn=0 allOut=" + (residual ? "true" : "false")) +
                " TrChat=missing PlaceholderAPI=missing";
            return new(profile.Header, profile.Files["server.jar"], profile.Files["HyObserver.jar"],
                Phase("QUERY", true), Phase("OBSERVER_STOP", false, retained), Phase("OBSERVER_START", false),
                Phase("PLUGIN_ENABLE", true), Phase("PLUGIN_PRE_DISABLE", true));
        }
        string State(string stage) => $"HYEVIDENCE stage={stage} plugin={(dual ? release + "/false" : "missing")} " +
            "mod=true ownIn=0 ownOut=false allIn=0 allOut=false TrChat=missing PlaceholderAPI=missing";
        return new(profile.Header, profile.Files["server.jar"], profile.Files["HyObserver.jar"],
            State("QUERY"), State("OBSERVER_STOP"));
    }

    internal bool Verify(Observation? observation, bool dual, bool pluginOnly)
    {
        if (observation == Expected(dual, pluginOnly)) return true;
        // Both FeudalKings loaders can keep the global channel name after all plugin
        // registrations have gone. Preserve that exact observation only as PARTIAL.
        Require(pluginOnly && profile.Build == "FeudalKings/1.0.1" && observation == Expected(false, true, true),
            "混合服核心、模组、插件或频道证据不符");
        return false;
    }

    internal Observation Inspect(IEnumerable<string> lines, bool dual, bool pluginOnly = false)
    {
        bool header = false;
        var events = new List<string>();
        foreach (var line in lines)
        {
            Require(!line.Contains("force exiting", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("not shutting down correctly", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("Error occurred while enabling ChatImage", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("Error occurred while disabling ChatImage", StringComparison.OrdinalIgnoreCase),
                "混合服插件失败或强制退出");
            header |= line.Contains(profile.Header, StringComparison.Ordinal);
            int index = line.IndexOf("HYEVIDENCE stage=", StringComparison.Ordinal);
            if (index < 0) continue;
            Require(line.Contains("[HyObserver]", StringComparison.Ordinal) ||
                line.Contains("[HyObserver/]", StringComparison.Ordinal), "混合服观察日志来源不符");
            string evidence = line[index..].TrimEnd();
            if (pluginOnly || evidence.StartsWith("HYEVIDENCE stage=QUERY ", StringComparison.Ordinal) ||
                evidence.StartsWith("HYEVIDENCE stage=OBSERVER_STOP ", StringComparison.Ordinal))
            {
                Require(header && events.Count < 5, "混合服观察事件重复或缺少核心版本");
                events.Add(evidence);
            }
        }
        Require(events.Count == (pluginOnly ? 5 : 2), "混合服启动、频道查询或停服证据数量错误");
        var actual = pluginOnly
            ? new Observation(profile.Header, profile.Files["server.jar"], profile.Files["HyObserver.jar"],
                events[2], events[4], events[0], events[1], events[3])
            : new Observation(profile.Header, profile.Files["server.jar"], profile.Files["HyObserver.jar"],
                events[0], events[1]);
        Verify(actual, dual, pluginOnly);
        return actual;
    }
}
