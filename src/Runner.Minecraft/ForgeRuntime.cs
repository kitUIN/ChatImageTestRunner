using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Runner.Minecraft;

public sealed record RuntimeFile(string Path, string Sha256, long Size);

/// <summary>Windows x64 client for the pinned Minecraft 1.20.1 / Forge 47.4.32 release.</summary>
public static class ForgeRuntime
{
    // Only the worker's embedded lock supplies paths, JVM options and classpath order.
    private sealed record Manifest(string[] Jvm, string[] Game, string[] ClassPath, RuntimeFile[] Files);
    private static readonly Manifest Lock;
    public static IReadOnlyList<RuntimeFile> Files { get; }
    public static string LockSha256 { get; }

    static ForgeRuntime()
    {
        using var resource = typeof(ForgeRuntime).Assembly.GetManifestResourceStream(
            typeof(ForgeRuntime), "forge-1.20.1-win-x64.lock.json")!;
        using var reader = new StreamReader(resource);
        var bytes = Encoding.UTF8.GetBytes(reader.ReadToEnd().ReplaceLineEndings("\n"));
        Lock = JsonSerializer.Deserialize<Manifest>(bytes)!;
        Files = Array.AsReadOnly(Lock.Files);
        LockSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    // Controller only. Resolve known cache locations and publish only exact content matches.
    public static IReadOnlyDictionary<string, string> LocateSources(string projectRoot)
    {
        var dist = Path.GetFullPath(Path.Combine(projectRoot, "tests/.local/forge-dist/client-1.20.1-47.4.32"));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var gradle = Environment.GetEnvironmentVariable("GRADLE_USER_HOME") ?? Path.Combine(home, ".gradle");
        var release = Files.Single(file => file.Path == "java/release");
        var java = new[]
        {
            Environment.GetEnvironmentVariable("JAVA_17_HOME"), Environment.GetEnvironmentVariable("JAVA_17_X64"),
            Environment.GetEnvironmentVariable("JDK_17_HOME"), Environment.GetEnvironmentVariable("JAVA_HOME"),
            Path.Combine(home, ".jdks/azul-17.0.12")
        }.FirstOrDefault(root => !string.IsNullOrWhiteSpace(root) && Matches(Path.Combine(root, "release"), release));

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Files)
        {
            if (result.ContainsKey(file.Sha256)) continue;
            var source = Path.Combine(dist, file.Path);
            if (file.Path.StartsWith("java/", StringComparison.Ordinal))
            {
                if (java == null) continue;
                source = Path.Combine(java, file.Path[5..]);
            }
            if (Matches(source, file))
            {
                result.Add(file.Sha256, Path.GetFullPath(source));
                continue;
            }

            if (!file.Path.StartsWith("libraries/", StringComparison.Ordinal)) continue;
            string[] parts = file.Path.Split('/');
            string group = string.Join('.', parts[1..^3]);
            var folder = Path.Combine(gradle, "caches/modules-2/files-2.1", group, parts[^3], parts[^2]);
            if (!Directory.Exists(folder)) continue;
            foreach (var hashDir in Directory.EnumerateDirectories(folder))
            {
                var candidate = Path.Combine(hashDir, parts[^1]);
                if (!Matches(candidate, file)) continue;
                result.Add(file.Sha256, Path.GetFullPath(candidate));
                break;
            }
        }
        return result;
    }

    private static bool Matches(string path, RuntimeFile expected)
    {
        if (!File.Exists(path)) return false;
        using var input = File.OpenRead(path);
        return input.Length == expected.Size && Convert.ToHexStringLower(SHA256.HashData(input)) == expected.Sha256;
    }

    /// <summary>Launch a fresh instance using the worker's already verified cache and two pinned mods.</summary>
    public static async Task<int> LaunchAsync(string runtimeRoot, string releaseJar, string driverJar,
        string releaseSha256, string evidenceDir, CancellationToken cancellationToken, string? driverSha256 = null,
        string role = "smoke-boot", string media = "", IReadOnlyDictionary<string, string>? network = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Forge 客户端需要 Windows x64");
        runtimeRoot = Path.GetFullPath(runtimeRoot);
        evidenceDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(evidenceDir));
        string id = Path.GetFileName(evidenceDir);
        if (!Regex.IsMatch(id, @"\A[0-9]{8}-[0-9]{6}-[0-9a-f]{8}\z") ||
            !Regex.IsMatch(releaseSha256, @"\A[0-9a-f]{64}\z") || runtimeRoot.Contains(Path.PathSeparator))
            throw new InvalidDataException("无效的 Forge 任务编号、发布摘要或运行目录");

        string game = Path.Combine(evidenceDir, "game");
        bool restart = role == "smoke-settings-restart";
        if (Directory.Exists(game) != restart || File.Exists(Path.Combine(evidenceDir, "boot.png")) ||
            restart && (!File.Exists(Path.Combine(evidenceDir, "smoke-settings.log")) ||
                File.GetAttributes(game).HasFlag(FileAttributes.ReparsePoint)) ||
            File.GetAttributes(evidenceDir).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("需要本次任务独立的空实例目录");
        bool multiplayer = role is "network-A" or "network-B";
        if (role is not ("smoke-boot" or "smoke-world" or "smoke-chat" or "smoke-commands" or "smoke-chat-commands"
            or "smoke-media" or "smoke-gif" or "smoke-history" or "smoke-attachment"
            or "smoke-parse" or "smoke-confirm" or "smoke-layout" or "smoke-settings" or "smoke-settings-restart"
            or "smoke-reload" or "smoke-recovery" or "smoke-rejoin" or "smoke-drop" or "smoke-paste-text"
            or "smoke-paste-image" or "smoke-draft" or "smoke-multi" or "smoke-cancel") && !multiplayer)
            throw new InvalidDataException("未知的客户端测试角色");
        if (media.Length > 0 && (!Uri.TryCreate(media, UriKind.Absolute, out var uri) ||
            uri.Scheme != "http" || uri.Host != "127.0.0.1" || uri.UserInfo.Length != 0))
            throw new InvalidDataException("只允许本机素材服务");
        string logPath = Path.Combine(evidenceDir, role + ".log");
        await using var log = new StreamWriter(new FileStream(logPath, FileMode.CreateNew, FileAccess.Write,
            FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
        Directory.CreateDirectory(Path.Combine(game, "mods"));
        Directory.CreateDirectory(Path.Combine(game, "tmp"));
        Directory.CreateDirectory(Path.Combine(game, "config"));
        string config = Path.Combine(game, "config", "chatimageconfig.json");
        if (role is "smoke-history" or "smoke-attachment")
            File.Copy(Path.Combine(evidenceDir, "config.json"), config);
        if (multiplayer)
            File.WriteAllText(config, JsonSerializer.Serialize(new { cachePath = "ChatImageCache", limitWidth = 125,
                limitHeight = 125, diskCacheEnabled = true, maxMemoryMB = 0, maxDiskCacheMB = 64, gifRate = 1.0 }));
        void Install(string source, string name, string? expected)
        {
            if (expected == null)
            {
                using var original = File.OpenRead(source);
                expected = Convert.ToHexStringLower(SHA256.HashData(original));
            }
            var destination = Path.Combine(game, "mods", name);
            if (!restart) File.Copy(source, destination);
            else if (File.GetAttributes(destination).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("重启时不能替换已安装制品");
            using var installed = File.OpenRead(destination);
            if (Convert.ToHexStringLower(SHA256.HashData(installed)) != expected)
                throw new InvalidDataException($"安装的 {name} 摘要不匹配");
        }
        Install(releaseJar, "ChatImage-release.jar", releaseSha256);
        Install(driverJar, "chatimage-test-forge-1.20.1.jar", driverSha256);
        if (!restart) File.WriteAllLines(Path.Combine(game, "options.txt"), [
            "onboardAccessibility:false", "pauseOnLostFocus:false", "renderDistance:3", "simulationDistance:5",
            "guiScale:2", "maxFps:40", "soundCategory_master:0.0", "skipMultiplayerWarning:true"
        ], Encoding.ASCII);

        var start = BuildStartInfo(runtimeRoot, game, evidenceDir, id, releaseSha256,
            multiplayer ? "ChatImage" + role[^1] : "ChatImageTest");
        start.Environment["CHATIMAGE_ROLE"] = role;
        start.Environment["CHATIMAGE_MEDIA"] = media;
        if (multiplayer)
        {
            if (network == null || !network.TryGetValue("CHATIMAGE_JOIN", out string? address)
                || !Regex.IsMatch(address, @"\A127\.0\.0\.1:[1-9][0-9]{0,4}\z") || int.Parse(address[10..]) > 65535)
                throw new InvalidDataException("联机服务只能绑定本机回环端口");
            foreach (var key in new[] { "WORLD", "JOIN", "NODE", "LEASE", "SUITE", "RECONNECT" })
                start.Environment["CHATIMAGE_" + key] = network["CHATIMAGE_" + key];
            start.ArgumentList.Add("--quickPlayMultiplayer");
            start.ArgumentList.Add(address);
        }
        cancellationToken.ThrowIfCancellationRequested();
        using var process = ProcessGuard.Start(start, out var lifetime);
        using var guard = lifetime;
        process.StandardInput.Close();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(multiplayer ? 30 : 7));
        var output = TextWriter.Synchronized(log);
        async Task CaptureAsync(StreamReader reader)
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                    output.WriteLine(line);
            }
            catch
            {
                // A full disk must not leave Java blocked on an unread pipe.
                timeout.Cancel();
                throw;
            }
        }
        var stdout = CaptureAsync(process.StandardOutput);
        var stderr = CaptureAsync(process.StandardError);
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Forge 客户端未在限定时间内完成测试");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return process.ExitCode == 0 && Directory.Exists(Path.Combine(game, "crash-reports")) &&
            Directory.EnumerateFiles(Path.Combine(game, "crash-reports")).Any() ? -1 : process.ExitCode;
    }

    private static ProcessStartInfo BuildStartInfo(string root, string game, string evidence, string id, string digest, string name)
    {
        var java = Path.Combine(root, "java");
        var start = new ProcessStartInfo(Path.Combine(java, "bin/java.exe"))
        {
            UseShellExecute = false, WorkingDirectory = game, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        // Do not pass controller credentials, inherited Java options or a developer classpath.
        start.Environment.Clear();
        foreach (string key in new[] { "SystemRoot", "WINDIR", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "ProgramData",
                     "ProgramFiles", "ProgramFiles(x86)", "USERNAME", "COMPUTERNAME", "PROCESSOR_ARCHITECTURE",
                     "NUMBER_OF_PROCESSORS", "OS", "SystemDrive" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        start.Environment["JAVA_HOME"] = java;
        start.Environment["PATH"] = Path.Combine(java, "bin") + Path.PathSeparator + Environment.SystemDirectory;
        start.Environment["TEMP"] = start.Environment["TMP"] = Path.Combine(game, "tmp");
        start.Environment["CHATIMAGE_EVIDENCE"] = evidence;
        start.Environment["CHATIMAGE_EXPECTED_SHA256"] = digest;
        var libraries = Path.Combine(root, "libraries").Replace('\\', '/');
        void Add(params string[] arguments)
        {
            foreach (string value in arguments) start.ArgumentList.Add(value);
        }
        // Local diagnostics only. Keep VM pauses out of the portable proof and public logs.
        Add("-Xmx2048m", "-Xlog:gc,safepoint:file=pauses.log:time,uptimemillis,tags:filecount=2,filesize=2M",
            "-Djava.io.tmpdir=" + Path.Combine(game, "tmp"), "-Dforge.logging.console.level=debug",
            "-Dchatimage.test.run=" + id);
        foreach (string option in Lock.Jvm)
            Add(option.Replace("${version_name}", "1.20.1").Replace("${classpath_separator}", Path.PathSeparator.ToString())
                .Replace("${library_directory}", libraries));
        // Short relative paths avoid the Windows 32K command line limit for nested user profiles.
        var relativeRoot = Path.GetRelativePath(game, root);
        Add("-cp", string.Join(Path.PathSeparator, Lock.ClassPath.Select(p => Path.Combine(relativeRoot, p))),
            "cpw.mods.bootstraplauncher.BootstrapLauncher");
        Add(Lock.Game);
        Add("--assetsDir", Path.Combine(root, "assets"), "--assetIndex", "5", "--version", "1.20.1",
            "--gameDir", game, "--username", name, "--accessToken", "0", "--width", "854", "--height", "480");
        return start;
    }
}
