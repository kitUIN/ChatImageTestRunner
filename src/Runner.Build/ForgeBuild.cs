using System.Text.Json;
using static Runner.Build.ForgeArtifacts;

namespace Runner.Build;

public sealed record BuildResult(string ReleasePath, string ReleaseSha256, string DriverPath, string DriverSha256,
    string CoreSha256, bool BootOnly = false, bool RequireBookChecks = false);

public static class ForgeBuild
{
    private static readonly SemaphoreSlim BuildLock = new(1, 1);

    public static Task<BuildResult> PrepareAsync(string projectRoot, string stateDir,
        IProgress<string>? progress, CancellationToken ct) => RunAsync(projectRoot, stateDir, false, progress, ct);

    public static Task<BuildResult> BuildAsync(string projectRoot, string stateDir,
        IProgress<string>? progress, CancellationToken ct) => RunAsync(projectRoot, stateDir, true, progress, ct);

    private static async Task<BuildResult> RunAsync(string projectRoot, string stateDir, bool fromSource,
        IProgress<string>? progress, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(stateDir);
        await BuildLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Archive validation and the initial input snapshot should not block the UI.
            return await Task.Run(() => PrepareCoreAsync(Path.GetFullPath(projectRoot), Path.GetFullPath(stateDir),
                    fromSource, progress, ct), ct)
                .ConfigureAwait(false);
        }
        catch (Exception e) when (e is KeyNotFoundException or FormatException or JsonException ||
                                  e is InvalidOperationException { Source: "System.Text.Json" })
        {
            throw new InvalidDataException("Forge 制品清单字段缺失或格式无效。", e);
        }
        finally { BuildLock.Release(); }
    }

    private static async Task<BuildResult> PrepareCoreAsync(string root, string state, bool fromSource,
        IProgress<string>? progress, CancellationToken ct)
    {
        var build = Path.Combine(state, "build");
        var relative = Path.GetRelativePath(root, build);
        Require(Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal),
                "构建缓存目录必须位于 ChatImage 源项目之外。");
        for (var dir = new DirectoryInfo(build); dir != null; dir = dir.Parent) NoLink(dir.FullName);
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent) NoLink(dir.FullName);
        Release? release = null;
        if (!fromSource)
        {
            progress?.Report("核验 Forge 1.20.1 发行清单、JAR 和 ChatImageCode。");
            release = ReadRelease(root);
        }
        ct.ThrowIfCancellationRequested();
        var jdk = Gradle.Jdk17();
        DriverProject project;
        if (fromSource || !File.Exists(Path.Combine(DriverProject.FindModule(root), "gradle.properties")))
        {
            var work = Path.Combine(build, "generate-" + Guid.NewGuid().ToString("N"));
            var source = SourceProject.Snapshot(root, work, ct);
            var module = await source.GenerateAsync(work, jdk, progress, ct);
            // A missing generated Gradle module never changes the user's release selection.
            release ??= await source.BuildAsync(work, build, jdk, progress, ct);
            project = DriverProject.Capture(root, release, jdk, progress, module);
            Require(!fromSource || !project.BootOnly, "新成品缺少完整驱动所需的配置字段，请检查本地 Maven 核心库。");
            Require(SourceProject.Snapshot(root, null, ct) == source, "构建期间工程模板发生变化，请重试。");
            Cleanup(work, progress);
        }
        else project = DriverProject.Capture(root, release!, jdk, progress);

        return await PrepareDriverAsync(build, jdk, release!, project, progress, ct);
    }

    internal static async Task<BuildResult> PrepareDriverAsync(string build, string jdk, Release release,
        DriverProject project, IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var cache = Path.Combine(build, project.Key);
        if (Directory.Exists(cache))
        {
            var result = VerifyCache(cache, project.Key, release, project.BootOnly);
            progress?.Report("已核验并复用 Forge 发行包和驱动。");
            return result;
        }

        var work = Path.Combine(build, "work-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        byte[] driver;
        if (project.LegacyCache is { } legacy)
        {
            progress?.Report("核验项目中与当前构建输入匹配的预编译驱动。");
            NoLink(Path.Combine(legacy, "build"));
            NoLink(Path.Combine(legacy, "build/libs"));
            driver = CachedDriver(legacy, Path.GetFileName(legacy), release, Path.Combine(legacy, "build/libs", DriverName), false);
        }
        else
        {
            progress?.Report("使用 JDK 17 与项目 Gradle Wrapper 编译、重映射独立测试驱动。");
            project.WriteTo(work);
            await Gradle.CompileAsync(work, jdk, "reobfJar", progress, ct);
            foreach (var (name, data) in project.Files)
                Require(File.ReadAllBytes(Path.Combine(work, name)).AsSpan().SequenceEqual(data), $"构建期间输入发生变化 {name}。");
            driver = await File.ReadAllBytesAsync(Path.Combine(work, "build/libs", DriverName), ct);
            VerifyDriver(driver, project.BootOnly);
        }

        // Readers only see a complete publication. A second controller may have
        // finished the same key first; validate its output before ever returning it.
        var stage = Path.Combine(work, "verified");
        Directory.CreateDirectory(stage);
        File.WriteAllBytes(Path.Combine(stage, release.File), release.Jar);
        File.WriteAllBytes(Path.Combine(stage, DriverName), driver);
        File.WriteAllBytes(Path.Combine(stage, "driver.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            file = DriverName, input_sha256 = project.Key, sha256 = Hash(driver),
            release_sha256 = release.Sha256, core_sha256 = release.CoreSha256, boot_only = project.BootOnly
        }));
        ct.ThrowIfCancellationRequested();
        try { Directory.Move(stage, cache); }
        catch (IOException) when (Directory.Exists(cache)) { }
        var published = VerifyCache(cache, project.Key, release, project.BootOnly);
        Require(published.DriverSha256 == Hash(driver), "同一组输入生成了不同的驱动。");
        Cleanup(work, progress);
        progress?.Report("已核验并保存 Forge 发行包和重映射驱动。");
        return published;
    }

    private static void Cleanup(string work, IProgress<string>? progress)
    {
        try { Directory.Delete(work, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            progress?.Report($"Gradle 临时目录仍在使用，未清理 {work}");
        }
    }

    internal static BuildResult VerifyCache(string cache, string key, Release release, bool bootOnly = false)
    {
        var path = Path.Combine(cache, release.File);
        NoLink(cache);
        NoLink(path);
        Require(Hash(File.ReadAllBytes(path)) == release.Sha256, "缓存发行包 SHA-256 不匹配。");
        var driverPath = Path.Combine(cache, DriverName);
        var driver = CachedDriver(cache, key, release, driverPath, bootOnly);
        return new(path, release.Sha256, driverPath, Hash(driver), release.CoreSha256, bootOnly, RequiresBookChecks(driver));
    }

    private static byte[] CachedDriver(string directory, string key, Release release, string path, bool bootOnly)
    {
        var manifest = Path.Combine(directory, "driver.json");
        NoLink(directory);
        NoLink(manifest);
        NoLink(path);
        var record = Json(File.ReadAllBytes(manifest));
        var data = File.ReadAllBytes(path);
        Require(record.GetProperty("file").GetString() == DriverName &&
                record.GetProperty("input_sha256").GetString() == key &&
                record.GetProperty("release_sha256").GetString() == release.Sha256 &&
                record.GetProperty("core_sha256").GetString() == release.CoreSha256 &&
                record.GetProperty("sha256").GetString() == Hash(data) &&
                (!record.TryGetProperty("boot_only", out var mode) || mode.GetBoolean() == bootOnly),
                "缓存驱动与构建输入、发行包、核心库或驱动 SHA-256 不匹配。");
        VerifyDriver(data, bootOnly);
        return data;
    }
}
