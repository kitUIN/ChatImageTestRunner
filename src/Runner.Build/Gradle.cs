using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Runner.Build;

internal static class Gradle
{
    private static string Java => OperatingSystem.IsWindows() ? "java.exe" : "java";
    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static string GradleHome => Environment.GetEnvironmentVariable("GRADLE_USER_HOME") ?? Path.Combine(Home, ".gradle");

    internal static string Jdk17()
    {
        foreach (var home in Candidates())
        {
            if (string.IsNullOrWhiteSpace(home)) continue;
            var release = Path.Combine(home, "release");
            if (File.Exists(Path.Combine(home, "bin", Java)) &&
                File.Exists(Path.Combine(home, "bin", OperatingSystem.IsWindows() ? "javac.exe" : "javac")) &&
                File.Exists(release) && Regex.IsMatch(File.ReadAllText(release), @"(?m)^JAVA_VERSION=""17[.""]"))
                return Path.GetFullPath(home);
        }
        throw new InvalidOperationException("主节点未找到 JDK 17，请安装完整 JDK 并设置 JAVA_17_HOME。");
    }

    private static IEnumerable<string?> Candidates()
    {
        foreach (var key in new[] { "JAVA_17_HOME", "JAVA_17_X64", "JAVA_HOME_17_X64", "JDK_17_HOME", "JDK17_HOME", "JAVA_HOME" })
            yield return Environment.GetEnvironmentVariable(key);
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var path = Path.Combine(folder.Trim('"'), Java);
            if (File.Exists(path))
                yield return (new FileInfo(path).ResolveLinkTarget(true) as FileInfo ?? new FileInfo(path)).Directory?.Parent?.FullName;
        }
        var locations = new List<string>
        {
            Path.Combine(Home, ".jdks"), Path.Combine(GradleHome, "jdks"), Path.Combine(Home, ".sdkman/candidates/java")
        };
        if (OperatingSystem.IsWindows())
        {
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            foreach (var vendor in new[] { "Java", "Eclipse Adoptium", "Zulu", "Microsoft" })
                locations.Add(Path.Combine(programs, vendor));
        }
        else locations.AddRange(["/usr/lib/jvm", "/Library/Java/JavaVirtualMachines"]);
        foreach (var root in locations.Where(Directory.Exists))
        foreach (var dir in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
            yield return OperatingSystem.IsMacOS() ? Path.Combine(dir, "Contents/Home") : dir;
    }

    internal static async Task GenerateAsync(string work, string jdk, string tool, CancellationToken ct)
    {
        var log = Path.Combine(work, "generate.log");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var exit = await RunJavaAsync(work, jdk, ["-jar", tool], log, null, timeout.Token);
            if (exit != 0) throw new InvalidOperationException($"ModMultiVersion 生成失败，退出码 {exit}，日志位于 {log}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"ModMultiVersion 生成超时，日志位于 {log}");
        }
    }

    internal static async Task CompileAsync(string work, string jdk, string task, IProgress<string>? progress, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        var log = Path.Combine(work, "build.log");
        var offline = Directory.Exists(Path.Combine(GradleHome, "caches"));
        try
        {
            var exit = await RunAsync(offline);
            if (exit != 0 && offline && File.ReadLines(log).Any(line =>
                    line.Contains("offline", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("was not found in any of the following sources", StringComparison.Ordinal)))
            {
                progress?.Report("本机 Gradle 依赖不完整，正在联网重试。");
                exit = await RunAsync(false);
            }
            if (exit != 0) throw new InvalidOperationException($"Gradle {task} 失败，退出码 {exit}，日志位于 {log}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Gradle {task} 超时，日志位于 {log}");
        }

        Task<int> RunAsync(bool cached)
        {
            List<string> args =
            [
                "-cp", "gradle/wrapper/gradle-wrapper.jar", "org.gradle.wrapper.GradleWrapperMain",
                task, "--no-daemon", "--console=plain", "-Dorg.gradle.java.home=" + jdk,
                // ForgeGradle probes its repositories even in offline mode. Bound
                // individual connections as well as the overall compilation.
                "-Dsun.net.client.defaultConnectTimeout=15000", "-Dsun.net.client.defaultReadTimeout=30000"
            ];
            if (cached) args.Add("--offline");
            return RunJavaAsync(work, jdk, args, log, progress, timeout.Token);
        }
    }

    private static async Task<int> RunJavaAsync(string work, string jdk, IEnumerable<string> args, string log,
        IProgress<string>? progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(Path.Combine(jdk, "bin", Java))
        {
            WorkingDirectory = work,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["JAVA_HOME"] = jdk;
        start.Environment["PATH"] = Path.Combine(jdk, "bin") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        await using var writer = TextWriter.Synchronized(new StreamWriter(log, append: true) { AutoFlush = true });
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Java。");
        var output = Task.WhenAll(CopyAsync(process.StandardOutput), CopyAsync(process.StandardError));
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (process.HasExited) { }
            await process.WaitForExitAsync();
            throw;
        }
        finally { await output; }
        return process.ExitCode;

        async Task CopyAsync(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                await writer.WriteLineAsync(line);
                if (line.StartsWith("> Task ", StringComparison.Ordinal)) progress?.Report(line);
            }
        }
    }
}
