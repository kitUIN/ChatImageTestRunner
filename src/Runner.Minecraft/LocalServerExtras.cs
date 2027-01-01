using System.Security.Cryptography;
using System.Text;
using static Runner.Minecraft.ServerRuntime;

namespace Runner.Minecraft;

public sealed record ServerAddon(string Name, string Jar, string Sha256);
public sealed record BukkitCore(string Name, string Version, string CoreHash, string UpstreamHash);

public sealed partial record LocalServerProbe
{
    // Import-only fallback for pinned Arclight installations with a shared observer.
    public string? ObserverSource { get; init; }
    // The read-only CIChannelAudit observer used by the original K15 runs.
    private const string ObserverHash = "856433c12b2bf5d931f6264ada33a8b4424a2a2841bf070cfedde4f2ac974e0d";

    private void CheckExtras(string? staged = null)
    {
        if (Hybrid != null)
        {
            Hybrid.CheckFiles(staged ?? Installation, staged != null, PluginHash != null, HybridPluginOnly,
                observerSource:ObserverSource);
            return;
        }
        static void Verify(string path, string sha)
        {
            Require(ValidDigest(sha) && File.Exists(path) &&
                !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) && Hash(path) == sha,
                $"兼容依赖缺失或摘要不匹配 {Path.GetFileName(path)}");
        }
        if (Addon != null && (staged == null || InstalledAddon != null))
        {
            Require(Path.GetExtension(Addon.Jar) == ".jar", "共装模组需要 JAR 文件");
            Verify(staged == null ? Addon.Jar : Path.Combine(staged, "mods", Path.GetFileName(Addon.Jar)), Addon.Sha256);
        }
        if (Bukkit == null) return;
        string root = staged ?? Installation;
        Verify(Path.Combine(root, "server.jar"), Bukkit.CoreHash);
        Verify(Path.Combine(root, "cache", $"mojang_{Minecraft}.jar"), Bukkit.UpstreamHash);
        Verify(Path.Combine(root, staged == null ? "" : "plugins", "CIChannelAudit.jar"), ObserverHash);
        if (staged != null)
            Require(Directory.GetFiles(Path.Combine(root, "plugins"), "*.jar").Length == 2, "插件目录含额外 JAR");
    }

    // Include the actual offline installation in the resume key. Do not follow junctions or
    // include worlds, config, or scripts from any previous server.
    public string InspectInstallation(CancellationToken ct)
    {
        CheckInputs();
        return InstallationDigest(Installation, false, ct);
    }

    // Inventory the same inputs as Stage(), never a whole previous instance.
    public IEnumerable<string> RuntimeFiles()
    {
        if (Bukkit != null)
        {
            yield return "server.jar";
            yield return $"cache/mojang_{Minecraft}.jar";
            yield return "CIChannelAudit.jar";
            yield break;
        }
        if (Hybrid != null)
        {
            foreach (var name in Hybrid.Files(HybridPluginOnly)) yield return name;
        }
        else
        {
            if (Loader == "fabric" || Arclight) yield return "server.jar";
            if (Loader == "fabric")
            {
                yield return "fabric-api.jar";
                if (File.Exists(Path.Combine(Installation, "fabric-server-launch.jar"))) yield return "fabric-server-launch.jar";
            }
            else if (JavaMajor == 8)
            {
                yield return LegacyForge;
                yield return LegacyServer;
            }
        }
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Installation, "libraries"), "*",
                     new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
                         AttributesToSkip = FileAttributes.ReparsePoint }))
            yield return Path.GetRelativePath(Installation, file).Replace('\\', '/');
    }

    private string InstallationDigest(string directory, bool staged, CancellationToken ct)
    {
        var root = new DirectoryInfo(directory);
        Require(root.Exists && !root.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            !new Uri(root.FullName).IsUnc, "缺少可信本机安装目录");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Include(string file)
        {
            ct.ThrowIfCancellationRequested();
            string path = Path.Combine(root.FullName, staged && file == "fabric-api.jar" ? "mods/fabric-api.jar" : file);
            Require(File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint),
                $"安装不完整或含链接 {file}");
            hash.AppendData(Encoding.UTF8.GetBytes(file + "\0" + Hash(path)));
        }
        void Tree(string folder)
        {
            var dir = new DirectoryInfo(Path.Combine(root.FullName, folder));
            Require(dir.Exists && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint), "安装目录缺少依赖或含链接");
            foreach (var item in dir.EnumerateFileSystemInfos().OrderBy(x => x.Name, StringComparer.Ordinal))
            {
                var relative = Path.Combine(folder, item.Name);
                if (item is DirectoryInfo) Tree(relative);
                else Include(relative);
            }
        }
        hash.AppendData(Encoding.UTF8.GetBytes(Hash(Path.Combine(JavaHome, "release")) + ModHash + PluginHash + Addon?.Sha256));
        if (Hybrid != null)
        {
            if (HybridPluginOnly) hash.AppendData("K15\0"u8);
            Hybrid.CheckFiles(directory, staged, PluginHash != null, HybridPluginOnly, hash, ObserverSource);
            hash.AppendData(Encoding.UTF8.GetBytes(Hybrid.CheckLibraries(directory, ct)));
        }
        else if (Bukkit != null)
            hash.AppendData(Encoding.UTF8.GetBytes(Bukkit.CoreHash + Bukkit.UpstreamHash + ObserverHash));
        else
        {
            if (Loader == "fabric" || Arclight) Include("server.jar");
            if (Loader == "fabric")
            {
                Include("fabric-api.jar");
                if (File.Exists(Path.Combine(root.FullName, "fabric-server-launch.jar"))) Include("fabric-server-launch.jar");
                else Require(File.Exists(Path.Combine(root.FullName, "libraries", $"fabric-loader-{LoaderVersion}.jar")),
                    "缺少计划指定的 Fabric Loader");
            }
            else if (JavaMajor == 8)
            {
                Include(LegacyForge);
                Include(LegacyServer);
            }
            else if (!Arclight)
                Require(File.Exists(Path.Combine(root.FullName, BootstrapPath)), $"缺少 {BootstrapPath}");
            Tree("libraries");
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private string LegacyForge => $"forge-{Minecraft}-{LoaderVersion}.jar";
    private string LegacyServer => $"minecraft_server.{Minecraft}.jar";

    private string BootstrapPath => Loader == "forge"
        ? $"libraries/net/minecraftforge/forge/{Minecraft}-{LoaderVersion}/win_args.txt"
        : $"libraries/net/neoforged/neoforge/{LoaderVersion}/win_args.txt";

    internal string VerifyChannels(string root, int round, int marker) =>
        VerifyChannels(root, round, marker, out _);

    private string VerifyChannels(string root, int round, int marker, out ChannelAudit audit)
    {
        Dictionary<string, string> Read(string phase)
        {
            string file = Path.Combine(root, "plugins/CIChannelAudit", phase + ".properties");
            string archive = Path.Combine(root, $"{phase}-{round}.properties");
            File.Move(file, archive);
            var fields = File.ReadLines(archive, Encoding.Latin1)
                .Where(s => s.Contains('=') && !s.StartsWith('#')).Select(s => s.Split('=', 2))
                .ToDictionary(p => p[0], p => p[1].Replace(@"\:", ":"));
            return fields.Where(x => ChannelFields.Contains(x.Key)).ToDictionary();
        }
        audit = new(Read("ready"), Read("disabled"));
        return CheckChannels(audit, marker);
    }

    // Keep only the observer's fixed channel fields. Never export arbitrary JVM properties.
    private static readonly string[] ChannelFields = ["phase", "server", "present", "pluginClass", "pluginSource",
        "pluginVersion", "enabled", "incoming", "outgoing", "sender", "receivers", "owned", "senders", "marker", "world"];
    private sealed record ChannelAudit(Dictionary<string, string> Ready, Dictionary<string, string> Disabled);

    private string CheckChannels(ChannelAudit audit, int marker)
    {
        string Check(Dictionary<string, string> fields, string phase, bool active)
        {
            Require(fields.Keys.All(ChannelFields.Contains), "K15 含未知字段");
            void Expect(string key, string value) =>
                Require(fields.GetValueOrDefault(key) == value, $"K15 {phase} 未确认 {key}={value}");
            Expect("phase", phase);
            Expect("server", Bukkit!.Name);
            Expect("present", "true");
            Expect("pluginClass", "io.github.kituin.chatimage.bukkit.ChatImagePlugin");
            Expect("pluginSource", ReleaseName);
            Expect("pluginVersion", Bukkit.Version);
            Expect("enabled", active ? "true" : "false");
            Expect("incoming", active ? "[chatimage:v2_c2s]" : "[]");
            Expect("outgoing", active ? "[chatimage:v2_s2c]" : "[]");
            Expect("sender", active ? "true" : "false");
            foreach (var key in new[] { "receivers", "owned", "senders" }) Expect(key, active ? "1" : "0");
            if (!active) return "";
            Expect("marker", marker.ToString());
            Require(Guid.TryParseExact(fields.GetValueOrDefault("world"), "D", out var world) && world != Guid.Empty,
                "K15 缺少世界 UUID");
            return world.ToString();
        }
        string id = Check(audit.Ready, "ready", true);
        Check(audit.Disabled, "disabled", false);
        return id;
    }
}
