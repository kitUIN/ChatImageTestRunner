using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Runner.Services;

public static class OfflineUpdate
{
    private const string Helper = "--runner-update-helper";
    private const string Staged = "staged.sha256";
    private const string Previous = "previous.sha256";
    private static readonly string? Product = Assembly.GetEntryAssembly()?.GetName().Name switch
    {
        "Runner.App" => "Runner.App",
        "Runner.Cli" => "Runner.Cli",
        _ => null
    };

    private static string LocalPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        if (full.StartsWith(@"\\", StringComparison.Ordinal) || (OperatingSystem.IsWindows() &&
            (full.AsSpan(2).Contains(':') || new DriveInfo(Path.GetPathRoot(full)!).DriveType == DriveType.Network)))
            throw new ArgumentException("更新只接受本机路径。");
        for (var item = full; item != null; item = Path.GetDirectoryName(item))
            if ((Directory.Exists(item) || File.Exists(item)) && File.GetAttributes(item).HasFlag(FileAttributes.ReparsePoint))
                throw new ArgumentException("更新路径不能包含符号链接或目录联接。");
        return full;
    }

    private static string Root(string dataDir, string product) => LocalPath(Path.Combine(dataDir, "updates", product));
    private static string Image(string root, string digest) => Path.Combine(root, digest + ".exe");
    private static FileStream Acquire(string root) =>
        File.Open(Path.Combine(root, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private static string Digest(string value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit)
        ? value.ToLowerInvariant() : throw new InvalidDataException("请输入完整的 SHA-256 摘要。");

    private static string ReadPointer(string root, string name)
    {
        var file = Path.Combine(root, name);
        if (new FileInfo(file).Length != 64) throw new InvalidDataException("更新记录已损坏。");
        return Digest(File.ReadAllText(file));
    }

    private static void WritePointer(string root, string name, string value)
    {
        var file = Path.Combine(root, name);
        File.WriteAllText(file + ".tmp", value);
        File.Move(file + ".tmp", file, true);
    }

    private static string Hash(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    // Read the .NET apphost bundle marker and manifest without loading the candidate as executable code.
    // The independently supplied SHA-256 establishes the exact build. These checks prevent product mixups.
    private static void CheckImage(string path, string product)
    {
        const string invalid = "请选择对应的 ChatImage Test Runner Windows x64 自包含单文件程序。";
        if (product is not ("Runner.Cli" or "Runner.App") || FileVersionInfo.GetVersionInfo(path).ProductName != product)
            throw new InvalidDataException(invalid);
        using var input = File.OpenRead(path);
        using var pe = new PEReader(input, PEStreamOptions.LeaveOpen);
        var data = pe.PEHeaders.SectionHeaders.FirstOrDefault(s => s.Name == ".data");
        if (pe.PEHeaders.CoffHeader.Machine != Machine.Amd64 || pe.PEHeaders.IsDll ||
            data.SizeOfRawData is <= 0 or > 4 * 1024 * 1024)
            throw new InvalidDataException(invalid);
        var section = new byte[data.SizeOfRawData];
        input.Position = data.PointerToRawData;
        input.ReadExactly(section);
        int index = section.AsSpan().IndexOf(Convert.FromHexString(
            "8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE"));
        if (index < sizeof(long)) throw new InvalidDataException(invalid);
        long offset = BinaryPrimitives.ReadInt64LittleEndian(section.AsSpan(index - sizeof(long)));
        if (offset <= data.PointerToRawData || offset >= input.Length)
            throw new InvalidDataException(invalid);
        input.Position = offset;
        var manifest = new byte[Math.Min(input.Length - offset, 4 * 1024 * 1024)];
        input.ReadExactly(manifest);
        foreach (var entry in new[] { product + ".dll", product + ".runtimeconfig.json", "Runner.Services.dll", "System.Private.CoreLib.dll" })
            if (manifest.AsSpan().IndexOf(Encoding.UTF8.GetBytes(entry)) < 0)
                throw new InvalidDataException(invalid);
    }

    internal static void ValidateCli(string path) => CheckImage(LocalPath(path),"Runner.Cli");

    public static async Task<string> StageAsync(string dataDir, string exePath, string expectedSha256, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDir);
        var expected = Digest(expectedSha256.Trim());
        var source = LocalPath(exePath);
        if (!Path.GetExtension(source).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择本机的 .exe 文件。");
        var product = Product ?? FileVersionInfo.GetVersionInfo(source).ProductName;
        if (product is not ("Runner.Cli" or "Runner.App"))
            throw new InvalidDataException("文件不是 ChatImage Test Runner 程序。");
        var root = Root(dataDir, product);
        Directory.CreateDirectory(root);
        using var gate = Acquire(root);
        var temp = Path.Combine(root, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var input = File.OpenRead(source))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                81920, FileOptions.Asynchronous))
            {
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
                output.Position = 0;
                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(output, ct).ConfigureAwait(false)) != expected)
                    throw new InvalidDataException("更新文件与公示 SHA-256 不符。");
            }
            CheckImage(temp, product);
            ct.ThrowIfCancellationRequested();
            var destination = Image(root, expected);
            File.Move(temp, destination, true);
            WritePointer(root, Staged, expected);
            return destination;
        }
        finally { File.Delete(temp); }
    }

    public static bool CanRollback(string dataDir)
    {
        if (Product is not { } product) return false;
        try
        {
            var root = Root(dataDir, product);
            return File.Exists(Image(root, ReadPointer(root, Previous)));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public static void ApplyOnExit(string dataDir, bool rollback)
    {
        if (!OperatingSystem.IsWindows() || Product is not { } product || Environment.ProcessPath is not { } process)
            throw new PlatformNotSupportedException("更新需要使用 Windows 单文件发行版。");
        var target = LocalPath(process);
        CheckImage(target, product);
        var dir = LocalPath(dataDir);
        var root = Root(dir, product);
        var pointer = rollback ? Previous : Staged;
        string next, backup;
        using (Acquire(root))
        {
            next = ReadPointer(root, pointer);
            var current = Hash(target);
            if (current == next) throw new InvalidOperationException("已在运行此版本。");
            backup = LocalPath(Image(root, current));
            if (target.Equals(backup, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("无法直接更新备份目录中的程序。");
            File.Copy(target, backup, true);
            if (Hash(backup) != current) throw new InvalidDataException("无法校验当前程序备份。");
        }
        // The backup itself is the helper. Wait for it to have opened this exact process and
        // verified the replacement before asking the application to exit.
        var nonce = Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(nonce));
        using var commit = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(nonce) + "-commit");
        using var child = Process.Start(new ProcessStartInfo(backup)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
            ArgumentList = { Helper, dir, Environment.ProcessId.ToString(), nonce, pointer, next }
        }) ?? throw new IOException("无法启动更新助手。");
        var timer = Stopwatch.StartNew();
        while (!ready.WaitOne(100))
            if (child.HasExited || timer.Elapsed > TimeSpan.FromSeconds(30))
                throw new IOException("更新助手未就绪。请检查程序目录写入权限、磁盘空间和更新文件。");
        commit.Set();
    }

    private static string EventName(string nonce) => @"Local\ChatImageRunner-Update-" + nonce;

    public static bool TryRunHelper(string[] args, out int exitCode)
    {
        exitCode = 2;
        if (args.FirstOrDefault() != Helper) return false;
        if (!OperatingSystem.IsWindows() || Product is null || args.Length != 6 || !int.TryParse(args[2], out int pid)
            || !Guid.TryParseExact(args[3], "N", out _) || args[4] is not (Staged or Previous))
            return true;
        try
        {
            ReplaceAfterExit(LocalPath(args[1]), pid, args[3], args[4], Digest(args[5]));
            exitCode = 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
        }
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static void ReplaceAfterExit(string dir, int pid, string nonce, string pointer, string next)
    {
        using var ready = EventWaitHandle.OpenExisting(EventName(nonce));
        using var commit = EventWaitHandle.OpenExisting(EventName(nonce) + "-commit");
        using var parent = Process.GetProcessById(pid);
        var target = LocalPath(parent.MainModule!.FileName);
        var root = Root(dir, Product!);
        var current = Hash(target);
        if (Environment.ProcessPath is not { } self || !Image(root, current).Equals(self, StringComparison.OrdinalIgnoreCase)
            || Hash(self) != current)
            throw new InvalidOperationException("更新助手与当前程序不匹配。");
        using var gate = Acquire(root);
        var candidate = LocalPath(Image(root, next));
        if (ReadPointer(root, pointer) != next || current == next)
            throw new InvalidDataException("更新记录已变更，请重新校验。");
        var pending = Path.Combine(Path.GetDirectoryName(target)!, ".runner-" + nonce + ".tmp");
        var saved = pending + ".bak";
        var previousFile = Path.Combine(root, Previous);
        var previous = File.Exists(previousFile) ? ReadPointer(root, Previous) : null;
        try
        {
            // Same-volume replacement is atomic even when the data directory is on another drive.
            File.Copy(candidate, pending);
            CheckImage(pending, Product!);
            if (Hash(pending) != next) throw new InvalidDataException("待更新版本的摘要发生变化。");
            ready.Set();
            // A slow helper may outlive the parent's readiness deadline. Only a confirmed
            // hand-off may change the installation when that process eventually exits.
            if (!commit.WaitOne(10_000)) throw new TimeoutException("原程序未确认更新。");
            if (!parent.WaitForExit(120_000)) throw new TimeoutException("等待旧程序退出超时。");
            try
            {
                if (Hash(target) != current || Hash(pending) != next)
                    throw new InvalidDataException("更新期间文件已被修改，已停止替换。");
                File.Replace(pending, target, saved);
                WritePointer(root, Previous, current);
                Restart(target, dir);
            }
            catch (Exception error)
            {
                if (File.Exists(saved))
                {
                    if (File.Exists(target)) File.Replace(saved, target, null);
                    else File.Move(saved, target);
                    if (previous == null) File.Delete(previousFile);
                    else WritePointer(root, Previous, previous);
                }
                File.WriteAllText(Path.Combine(root, "last-error.txt"), $"{DateTimeOffset.Now:O} {error.Message}");
                if (File.Exists(target) && Hash(target) == current)
                    Restart(target, dir);
                throw;
            }
            File.Delete(saved);
        }
        finally { File.Delete(pending); }
    }

    private static void Restart(string target, string dir)
    {
        var start = new ProcessStartInfo(target)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(target)!
        };
        if (Product == "Runner.Cli") start.ArgumentList.Add(File.Exists(Path.Combine(dir, "agent.json")) ? "agent-start" : "status");
        start.ArgumentList.Add("--data-dir");
        start.ArgumentList.Add(dir);
        using var child = Process.Start(start) ?? throw new IOException("无法重启程序。");
        if (child.WaitForExit(2000) && child.ExitCode != 0)
            throw new IOException("新程序未能正常启动。");
    }
}
