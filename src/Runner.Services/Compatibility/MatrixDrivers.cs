using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Runner.Minecraft;
using SkiaSharp;

namespace Runner.Services.Compatibility;

/// <summary>
/// A worker-local allowlist. Neither CSV fields nor controller messages supply paths,
/// command line fragments, environment variables, executables or interpreter options.
/// </summary>
public sealed partial class MatrixDrivers
{
    private sealed record Pin(string Path, string Sha256);
    private sealed record Registration(string[] Items, Pin Executable, Dictionary<string, Pin> Inputs,
        Pin? PythonScript = null, int TimeoutSeconds = 1800);
    private sealed record Registry(int Version, Registration[] Drivers);
    private sealed record Entry(Registration Driver, string Fingerprint, string? Error);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private static string Digest<T>(T value) => Runner.Core.Protocol.Digest(value);

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException(reason);
    }

    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    public MatrixDrivers(string registryPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(registryPath))!;
        Require(new FileInfo(registryPath).Length <= 16 * 1024 * 1024, "驱动登记文件过大");
        var registry = JsonSerializer.Deserialize<Registry>(File.ReadAllText(registryPath), CompatPlan.Json);
        if (registry is not { Version: 1 }) throw new InvalidDataException("驱动登记版本必须为 1");
        var inspected = new HashSet<Pin>();

        Pin Resolve(Pin pin)
        {
            Require(pin != null && IsHash(pin.Sha256), "驱动文件缺少有效的 SHA-256");
            var path = Path.GetFullPath(pin!.Path, directory);
            Require(!new Uri(path).IsUnc, "驱动必须位于本机");
            return pin with { Path = path };
        }

        foreach (var registration in registry.Drivers)
        {
            if (registration is not { Items.Length: > 0, TimeoutSeconds: >= 1 and <= 86400 })
                throw new InvalidDataException("驱动缺少分项或超时秒数无效");
            var driver = registration with
            {
                Executable = Resolve(registration.Executable),
                Inputs = registration.Inputs.ToDictionary(p => p.Key, p => Resolve(p.Value)),
                PythonScript = registration.PythonScript is { } script ? Resolve(script) : null
            };
            Require(!OperatingSystem.IsWindows() ||
                driver.Executable.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase), "需要已锁定的可执行文件");
            string? error = null;
            foreach (var pin in Files(driver))
            {
                if (inspected.Contains(pin)) continue;
                try
                {
                    using var file = OpenVerified(pin);
                    inspected.Add(pin);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    error = $"驱动依赖缺失或摘要不符，{Path.GetFileName(pin.Path)}";
                    break;
                }
            }
            // Capability identity is portable across different cache locations
            // and registration order. The lease binds the selected item separately.
            var fingerprint = Digest(new
            {
                registry.Version,
                executable = driver.Executable.Sha256,
                pythonScript = driver.PythonScript?.Sha256,
                inputs = driver.Inputs.OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => new { p.Key, p.Value.Sha256 }).ToArray()
            });
            var entry = new Entry(driver, fingerprint, error);
            foreach (var id in driver.Items)
                Require(!string.IsNullOrWhiteSpace(id) && entries.TryAdd(id, entry), "驱动分项重复或为空");
        }
    }

    private static IEnumerable<Pin> Files(Registration driver)
    {
        yield return driver.Executable;
        if (driver.PythonScript != null) yield return driver.PythonScript;
        foreach (var input in driver.Inputs.Values) yield return input;
    }

    private static FileStream OpenVerified(Pin pin)
    {
        Require(!File.GetAttributes(pin.Path).HasFlag(FileAttributes.ReparsePoint), "驱动文件不能是链接");
        var stream = File.OpenRead(pin.Path);
        try
        {
            Require(Convert.ToHexStringLower(SHA256.HashData(stream)) == pin.Sha256, "驱动文件摘要已变化");
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public string? UnavailableReason(MatrixItem item)
    {
        if (item.Blocker != null) return item.Blocker;
        if (!entries.TryGetValue(item.Id, out var entry)) return "本机未登记此分项的驱动";
        if (entry.Error != null) return entry.Error;
        if (item.Jars.Length == 0 || item.Jars.Length != item.JarHashes.Length ||
            item.Jars.Where((name, i) => !entry.Driver.Inputs.TryGetValue(name, out var pin)
                || pin.Sha256 != item.JarHashes[i]).Any())
            return "驱动登记的成品与计划不符";
        return null;
    }

    public string? Fingerprint(MatrixItem item) => UnavailableReason(item) == null ? entries[item.Id].Fingerprint : null;

    public async Task<byte[]> RunAsync(MatrixItem item, string challenge, string dataDir, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (UnavailableReason(item) is { } reason) throw new InvalidOperationException(reason);
        var entry = entries[item.Id];
        var driver = entry.Driver;
        var binding = Bind(item, challenge, entry.Fingerprint);
        // Keep the handles open through process exit. On Windows FileShare.Read
        // prevents writes or replacement between re-hashing and use by the driver.
        var handles = new List<FileStream>();
        try
        {
            foreach (var pin in Files(driver).Distinct())
            {
                ct.ThrowIfCancellationRequested();
                handles.Add(OpenVerified(pin));
            }
            var root = Path.GetFullPath(Path.Combine(dataDir, "instances", "driver-" + challenge));
            Require(!Directory.Exists(root), "驱动实例已存在，不能复用旧证据");
            Directory.CreateDirectory(root);
            var request = new { binding, item, inputs = driver.Inputs.ToDictionary(p => p.Key, p => p.Value.Path) };
            var path = Path.Combine(root, "request.json");
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(file, request, CompatPlan.Json, ct);
            await ExecuteAsync(driver, root, path, ct);
            var receipt = LocalEvidence(root, "receipt.json");
            Require(receipt.Length is > 0 and <= ReceiptLimit, "驱动收据大小无效");
            byte[] bytes = await File.ReadAllBytesAsync(receipt.FullName, ct);
            var result = Parse(bytes);
            Verify(result, item, binding, result.Status);
            CheckFiles(root, result, ct);
            return bytes;
        }
        finally
        {
            foreach (var handle in handles) handle.Dispose();
        }
    }

    internal static void Replay(string dataDir, string challenge, byte[] bytes)
    {
        Require(Guid.TryParseExact(challenge, "N", out _), "驱动租约无效");
        var root = Path.Combine(dataDir, "instances", "driver-" + challenge);
        var receipt = LocalEvidence(root, "receipt.json");
        Require(receipt.Length == bytes.Length && File.ReadAllBytes(receipt.FullName).AsSpan().SequenceEqual(bytes),
            "本机驱动收据已变化");
        CheckFiles(root, Parse(bytes), default);
    }

    private static void CheckFiles(string root, Receipt result, CancellationToken ct)
    {
        Require(!File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint), "驱动实例不能是链接");
        foreach (var proof in result.Evidence.Values.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            var file = LocalEvidence(root, proof.File);
            Require(file.Length > 0 && CompatPlan.Digest(file.FullName) == proof.Sha256, "驱动原始证据为空或摘要不符");
            if (proof == result.Evidence.GetValueOrDefault("frame"))
            {
                Require(file.Length <= 8 * 1024 * 1024, "驱动帧过大");
                using var codec = SKCodec.Create(file.FullName);
                if (codec == null || codec.EncodedFormat != SKEncodedImageFormat.Png || codec.FrameCount > 1 ||
                    (long)codec.Info.Width * codec.Info.Height > 4096 * 2160 ||
                    codec.GetPixels(codec.Info, out var pixels) != SKCodecResult.Success || pixels.Length == 0)
                    throw new InvalidDataException("缺少可解码的单帧 PNG 证据");
            }
        }
    }

    private static FileInfo LocalEvidence(string root, string name)
    {
        var path = root;
        foreach (var segment in name.Split('/'))
        {
            path = Path.Combine(path, segment);
            Require(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), "驱动证据不能是链接");
        }
        return new FileInfo(path);
    }

    private static async Task ExecuteAsync(Registration driver, string root, string request, CancellationToken ct,
        IReadOnlyDictionary<string,string>? javaHomes = null)
    {
        var start = new ProcessStartInfo(driver.Executable.Path)
        {
            UseShellExecute = false, WorkingDirectory = root, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "ProgramData",
            "ProgramFiles", "ProgramFiles(x86)", "USERNAME", "COMPUTERNAME", "PROCESSOR_ARCHITECTURE",
            "NUMBER_OF_PROCESSORS", "OS", "SystemDrive" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        start.Environment["PATH"] = Path.GetDirectoryName(driver.Executable.Path) + Path.PathSeparator + Environment.SystemDirectory;
        start.Environment["TEMP"] = start.Environment["TMP"] = Directory.CreateDirectory(Path.Combine(root, "tmp")).FullName;
        if (javaHomes != null) start.Environment["CIT_JAVA_HOMES"] = Runner.Core.Protocol.Encode(javaHomes);
        if (driver.PythonScript is { } python)
            foreach (string arg in new[] { "-I", "-B", "-X", "utf8", python.Path }) start.ArgumentList.Add(arg);
        start.ArgumentList.Add(request);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(driver.TimeoutSeconds));
        using var process = new Process { StartInfo = start };
        ct.ThrowIfCancellationRequested();
        Require(process.Start(), "无法启动兼容驱动");
        try
        {
            using var guard = ProcessGuard.Attach(process);
            process.StandardInput.Close();
            var output = Drain(process.StandardOutput.BaseStream, "stdout.log");
            var errors = Drain(process.StandardError.BaseStream, "stderr.log");
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(output, errors).WaitAsync(timeout.Token);
            }
            finally
            {
                // Closing the job also interrupts anonymous pipe reads when descendants
                // inherited the output handles, including after driver cancellation.
                guard.Dispose();
                try { await Task.WhenAll(output, errors); }
                catch (Exception) when (timeout.IsCancellationRequested) { }
            }
            Require(process.ExitCode == 0, $"兼容驱动退出码 {process.ExitCode}，实例 {Path.GetFileName(root)}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"兼容驱动超时，实例 {Path.GetFileName(root)}");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync();
            }
        }

        async Task Drain(Stream stream, string file)
        {
            await using var log = File.Create(Path.Combine(root, file));
            var buffer = new byte[16384];
            int n;
            while ((n = await stream.ReadAsync(buffer, timeout.Token)) > 0)
            {
                if (log.Length < 8 * 1024 * 1024) await log.WriteAsync(buffer.AsMemory(0, n), timeout.Token);
            }
        }
    }
}
