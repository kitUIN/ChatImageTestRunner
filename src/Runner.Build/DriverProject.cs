using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Runner.Build.ForgeArtifacts;

namespace Runner.Build;

internal sealed record DriverProject(string Key, Dictionary<string, byte[]> Files, string? LegacyCache, bool BootOnly)
{
    private const string Package = "src/main/java/chatimage/tests/";
    private const string Subscriber = "@Mod.EventBusSubscriber(modid = \"chatimage\", value = Dist.CLIENT)";
    private static readonly string[] Template =
    [
        "build.gradle", "src/main/resources/META-INF/mods.toml", "src/main/resources/pack.mcmeta",
        Package + "ChatImageTest.java", Package + "ChatImageNetwork.java", Package + "ChatImageWire.java"
    ];
    internal static readonly string[] GradleFiles =
    [
        "settings.gradle", "gradle.properties", "gradle/wrapper/gradle-wrapper.jar",
        "gradle/wrapper/gradle-wrapper.properties"
    ];

    // Snapshot the exact bytes before hashing. Gradle sees only this copy, even if the
    // user regenerates the module or assembles a new release while it is running.
    internal static string FindModule(string root)
    {
        var module = Path.Combine(root, "forge/forge-1.20");
        if (!File.Exists(Path.Combine(module, "gradle.properties")))
            module = Path.Combine(root, "tests/.local/forge-1.20/build/forge/forge-1.20");
        return module;
    }

    internal static DriverProject Capture(string root, Release release, string jdk, IProgress<string>? progress,
        string? generatedModule = null)
    {
        var module = generatedModule ?? FindModule(root);
        var drivers = Path.Combine(root, "tests/drivers");
        var files = new Dictionary<string, byte[]>
        {
            ["input/release.jar"] = release.Jar,
            ["input/core.jar"] = release.Core
        };
        var runtime = Hash(File.ReadAllBytes(Path.Combine(jdk, "release")));
        var legacy = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["runtime/release"] = runtime, ["input/release.jar"] = release.Sha256
        };
        foreach (var name in GradleFiles)
        {
            files[name] = File.ReadAllBytes(Path.Combine(module, name));
            legacy["module/" + name] = Hash(files[name]);
        }
        var properties = Encoding.UTF8.GetString(files["gradle.properties"]).TrimStart('\uFEFF');
        Require(Regex.IsMatch(properties, @"(?m)^minecraft_version\s*=\s*1\.20\.1\s*$") &&
                Regex.IsMatch(properties, @"(?m)^forge_version\s*=\s*47\.\d+\.\d+\s*$"),
                "需要已生成的 Forge 1.20.1（Forge 47）Gradle 工程。");
        // Additional subscribers and the isolated clipboard adapter are part of the cache key.
        var template = Path.Combine(drivers, "forge-release");
        var extras = Directory.EnumerateFiles(Path.Combine(template, Package), "ChatImage*.java")
            .Select(path => Package + Path.GetFileName(path))
            .Append("src/main/resources/chatimage-input.mixins.json")
            .Where(name => File.Exists(Path.Combine(template, name)));
        foreach (var name in Template.Union(extras, StringComparer.Ordinal))
        {
            files[name] = File.ReadAllBytes(Path.Combine(drivers, "forge-release", name));
            legacy["forge-release/" + name] = Hash(files[name]);
        }
        bool bootOnly = false;
        foreach (var name in new[] { "forge-1.20/ChatImageSmoke.java", "forge-1.20-cache/ChatImageCacheSmoke.java" })
        {
            var raw = File.ReadAllBytes(Path.Combine(drivers, name));
            legacy["src/" + name] = Hash(raw);
            var source = Encoding.UTF8.GetString(raw).ReplaceLineEndings("\n");
            var index = source.IndexOf(Subscriber, StringComparison.Ordinal);
            Require(index >= 0 && index == source.LastIndexOf(Subscriber, StringComparison.Ordinal),
                    $"{name} 的 Forge 订阅声明缺失或重复。");
            var output = Package + Path.GetFileName(name);
            files[output] = Encoding.UTF8.GetBytes(source.Remove(index, Subscriber.Length));
            if (name.EndsWith("/ChatImageSmoke.java", StringComparison.Ordinal) &&
                new[] { "autoUseFileName", "gifRate" }.Any(field =>
                    source.Contains("ChatImage.CONFIG." + field, StringComparison.Ordinal) &&
                    release.ConfigClass.AsSpan().IndexOf(Encoding.ASCII.GetBytes(field)) < 0))
            {
                progress?.Report("发行包缺少新版聊天测试所需的配置字段，使用兼容的 boot 订阅器。");
                using var stream = typeof(DriverProject).Assembly.GetManifestResourceStream("ChatImageSmoke.java")!;
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                files[output] = buffer.ToArray();
                bootOnly = true;
            }
        }

        // Legacy caches are usable only if the original runner would have computed
        // the same key. Never search by jar name, modification time or release alone.
        string? cache = null;
        var script = Path.Combine(root, "tests/clients/forge_driver.py");
        var wrapper = OperatingSystem.IsWindows() ? "gradlew.bat" : "gradlew";
        if (!bootOnly && generatedModule == null && File.Exists(script) && File.Exists(Path.Combine(module, wrapper)))
        {
            legacy["driver.py"] = Hash(File.ReadAllBytes(script));
            legacy["module/" + wrapper] = Hash(File.ReadAllBytes(Path.Combine(module, wrapper)));
            // json.dumps(sort_keys=True) uses these spaces. All keys and digests here are ASCII.
            var json = "{" + string.Join(", ", legacy.Select(p => $"\"{p.Key}\": \"{p.Value}\"")) + "}";
            var key = Hash(Encoding.ASCII.GetBytes(json));
            var directory = Path.Combine(root, "tests/.local/driver-cache", key);
            if (Directory.Exists(directory)) cache = directory;
        }
        var inputs = new SortedDictionary<string, string>(StringComparer.Ordinal) { ["jdk17"] = runtime };
        foreach (var (name, data) in files) inputs[name] = Hash(data);
        return new(Hash(JsonSerializer.SerializeToUtf8Bytes(inputs)), files, cache, bootOnly);
    }

    internal void WriteTo(string work)
    {
        foreach (var (name, bytes) in Files)
        {
            var file = Path.Combine(work, name);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, bytes);
        }
    }
}
