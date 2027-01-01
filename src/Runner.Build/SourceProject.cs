using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Runner.Build.ForgeArtifacts;

namespace Runner.Build;

internal sealed record SourceProject(string InputSha256, string Tool)
{
    internal const string Module = "forge/forge-1.20";

    // Keep the original runner's ordered path + NUL + raw SHA-256 fingerprint.
    // forge-1.20 uses only these two template roots and no 26.x overlays.
    internal static SourceProject Snapshot(string root, string? destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var names = new SortedSet<string>(StringComparer.Ordinal) { "version.txt", "code_version.txt" };
        foreach (var dir in new[] { "forge", "tool", ".idea", Module, Module + "/gradle", Module + "/gradle/wrapper" })
            NoLink(Path.Combine(root, dir));
        IncludeTree("origin");
        IncludeTree("forge/origin");
        foreach (var name in new[] { ".idea/ModAliasState.xml", ".idea/ModMultiLoaders.xml", Module + "/.placeholder",
                     Module + "/support_version.txt", Module + "/gradle/wrapper/gradle-wrapper.jar",
                     Module + "/gradle/wrapper/gradle-wrapper.properties" })
            if (File.Exists(Path.Combine(root, name))) names.Add(name);
        Require(names.Any(n => n.StartsWith(Module + "/", StringComparison.Ordinal)), "未找到 forge-1.20 目标声明。");
        var tools = Directory.GetFiles(Path.Combine(root, "tool"), "ModMultiVersionTool*.jar");
        Require(tools.Length == 1, "工程 tool 目录必须包含且只包含一个 ModMultiVersionTool*.jar。");
        var tool = "tool/" + Path.GetFileName(tools[0]);
        names.Add(tool);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(root, name);
            NoLink(path);
            var bytes = File.ReadAllBytes(path);
            hash.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
            hash.AppendData(SHA256.HashData(bytes));
            if (destination == null) continue;
            var copy = Path.Combine(destination, name);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.WriteAllBytes(copy, bytes);
        }
        return new(Convert.ToHexStringLower(hash.GetHashAndReset()), tool);

        void IncludeTree(string relative)
        {
            ct.ThrowIfCancellationRequested();
            var directory = Path.Combine(root, relative);
            NoLink(directory);
            foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
            {
                Require(!item.Attributes.HasFlag(FileAttributes.ReparsePoint), $"模板路径不允许符号链接 {item.FullName}。");
                var name = relative + "/" + item.Name;
                if (item is FileInfo) names.Add(name);
                else if (item.Name is not (".gradle" or "run" or "runs" or "logs" or "saves" or "out" or "build"))
                    IncludeTree(name);
            }
        }
    }

    internal async Task<string> GenerateAsync(string work, string jdk, IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report("使用项目 ModMultiVersionTool 在隔离目录生成 forge-1.20。");
        await Gradle.GenerateAsync(work, jdk, Tool, ct);
        var module = Path.Combine(work, Module);
        foreach (var name in DriverProject.GradleFiles.Append("build.gradle").Append("gradlew").Append("gradlew.bat"))
            Require(File.Exists(Path.Combine(module, name)), $"生成的 Forge 工程缺少 {name}，请检查 {work} 中的 generate.log。");
        var props = File.ReadAllText(Path.Combine(module, "gradle.properties"));
        foreach (var (field, pattern) in new[] { ("minecraft_version", @"1\.20\.1"), ("minecraft_version_name", @"1\.20\.1"),
                     ("forge_version", @"47\.\d+\.\d+"), ("targetJavaVersion", "17") })
        {
            var matches = Regex.Matches(props, $@"(?m)^{field}[ \t]*=[ \t]*(\S+)");
            Require(matches.Count == 1 && Regex.IsMatch(matches[0].Groups[1].Value, $@"\A{pattern}\z"),
                $"生成的 Forge 1.20.1 工程中 {field} 不匹配。");
        }
        return module;
    }

    internal async Task<Release> BuildAsync(string work, string build, string jdk, IProgress<string>? progress, CancellationToken ct)
    {
        var version = Version(work, "version.txt");
        var code = Version(work, "code_version.txt");
        var maven = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".m2/repository/io/github/kituin/ChatImageCode", code, $"ChatImageCode-{code}.jar");
        if (!File.Exists(maven)) throw new FileNotFoundException($"主节点缺少本地 Maven 核心库 {maven}。", maven);
        NoLink(maven);
        var coreSha = Hash(File.ReadAllBytes(maven));
        var jdkSha = Hash(File.ReadAllBytes(Path.Combine(jdk, "release")));
        var key = Hash(Encoding.ASCII.GetBytes(InputSha256 + coreSha + jdkSha));
        var cache = Path.Combine(build, "source-" + key);
        NoLink(cache);
        if (!Directory.Exists(cache))
        {
            progress?.Report($"使用 JDK 17 构建 Forge 1.20.1，核验本地 Maven ChatImageCode {code}。");
            await Gradle.CompileAsync(Path.Combine(work, Module), jdk, "build", progress, ct);
            var file = $"ChatImage-{version}+1.20.1+forge.jar";
            var stage = Path.Combine(work, "ChatImage-jar");
            var path = Path.Combine(stage, version, file);
            NoLink(stage);
            NoLink(Path.Combine(stage, version));
            NoLink(path);
            var data = await File.ReadAllBytesAsync(path, ct);
            var manifest = new
            {
                version, code_version = code, protocol = 2, core_sha256 = coreSha,
                targets = new Dictionary<string, object>
                {
                    ["forge-1.20"] = new { file = "forge/" + file, minecraft = "1.20.1", sha256 = Hash(data), input_sha256 = InputSha256 }
                }
            };
            var record = Path.Combine(stage, $"ChatImage-{version}-builds.json");
            await File.WriteAllBytesAsync(record, JsonSerializer.SerializeToUtf8Bytes(manifest), ct);
            VerifySource(ReadRelease(work, stage, InputSha256), coreSha, work);
            Require(Hash(File.ReadAllBytes(maven)) == coreSha, "构建期间本地 Maven 核心库发生变化。");
            ct.ThrowIfCancellationRequested();
            // The mod's Gradle manifest includes a timestamp. Publish once per input,
            // so concurrent sessions all pin the same verified JAR.
            try { Directory.Move(stage, cache); }
            catch (IOException) when (Directory.Exists(cache)) { }
        }
        else progress?.Report("核验相同源码、JDK 和 Maven 核心库生成的 Forge 缓存。");
        var release = ReadRelease(work, cache, InputSha256);
        VerifySource(release, coreSha, work);
        return release;
    }
}
