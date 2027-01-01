using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Runner.Core;
using Runner.Minecraft;
using Runner.Multiplayer;
using Runner.Testing;

namespace Runner.Worker;

public sealed class BootExecutor(string dataDir)
{
    public Func<bool> AllowClient { get; init; } = () => true;
    public Func<bool> AllowServer { get; init; } = () => false;
    public Func<bool> AllowNetwork { get; init; } = () => false;
    public Func<bool> HasConsent { get; init; } = () => false;
    private readonly SemaphoreSlim exclusive = new(1, 1);
    private readonly VerifiedCache cache = new(Path.Combine(dataDir, "cache"), shareRuntime: true);
    private static readonly string runtime = $"runtime/{ForgeRuntime.LockSha256}";
    public static string JavaPath(string dataDir) =>
        new VerifiedCache(Path.Combine(dataDir, "cache")).Location($"{runtime}/java/bin/java.exe");
    public long CacheBytes => cache.Bytes;

    public async Task ClearAsync()
    {
        if (!await exclusive.WaitAsync(0)) throw new InvalidOperationException("请在任务结束后清理缓存");
        try { await Task.Run(cache.Clear); }
        finally { exclusive.Release(); }
    }

    public Capacity Inspect(bool allow, int memoryMb)
    {
        bool windows = OperatingSystem.IsWindows() && RuntimeInformation.OSArchitecture == Architecture.X64;
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        long free = windows && GlobalMemoryStatusEx(ref status) ? (long)(status.Available / 1048576) : 0;
        long disk = new DriveInfo(Path.GetPathRoot(dataDir)!).AvailableFreeSpace / 1048576;
        bool graphics = windows && Environment.UserInteractive && GetSystemMetrics(0) > 0;
        return new Capacity(windows, graphics, allow && AllowClient(), Math.Min(memoryMb, free), disk, ForgeRuntime.LockSha256,
            512 + ForgeRuntime.Files.Sum(f => f.Size) / 1048576, allow && AllowServer(), allow && AllowNetwork(),
            HasConsent(), ServerRuntime.LockSha256, graphics ? 2 : 0, 1);
    }

    public async Task<BootResult> ExecuteAsync(Assignment task, string node, Func<int> memoryLimit, IWorkSource source,
        Action<string> progress, CancellationToken ct)
    {
        task.Validate(node, ForgeRuntime.LockSha256);
        await exclusive.WaitAsync(ct);
        try
        {
            CheckHost();
            var plan = task.Plan;
            string release = $"jars/{plan.Release.Sha256}/release.jar";
            string driver = $"jars/{plan.Driver.Sha256}/driver.jar";
            var required = ForgeRuntime.Files.Where(f => !plan.IsServer || f.Path.StartsWith("java/"));
            if (plan.NeedsServer) required = required.Concat(ServerRuntime.Files);
            List<RuntimeFile> files = required.Select(f => f with { Path = $"{runtime}/{f.Path}" }).ToList();
            files.Add(new RuntimeFile(release, plan.Release.Sha256, plan.Release.Size));
            files.Add(new RuntimeFile(driver, plan.Driver.Sha256, plan.Driver.Size));
            progress("检查 Java、Forge、游戏资源与制品摘要");
            await cache.PopulateAsync(files, source, progress, ct);
            string releasePath = cache.Location(release);
            string driverPath = cache.Location(driver);
            VerifyJars(releasePath, driverPath, plan);
            CheckHost();
            ct.ThrowIfCancellationRequested();
            string dir = Path.Combine(dataDir, "instances", task.RunId);
            if (Directory.Exists(dir)) throw new InvalidOperationException("隔离实例编号冲突");
            Directory.CreateDirectory(dir);
            if (plan.Session != null)
                return await RunSessionAsync(cache.Location(runtime), releasePath, driverPath, task, dir, progress, ct);
            progress("启动 Minecraft 1.20.1，等待主菜单帧");
            int exit = await ForgeRuntime.LaunchAsync(cache.Location(runtime), releasePath, driverPath,
                plan.Release.Sha256, dir, ct, plan.Driver.Sha256);
            progress("采集游戏帧与驱动事件");
            var log = BootEvidence.ExtractLog(await File.ReadAllTextAsync(Path.Combine(dir, "smoke-boot.log"), ct));
            string png = Path.Combine(dir, "boot.png");
            byte[] frame = File.Exists(png) && new FileInfo(png).Length <= 2097152 ? await File.ReadAllBytesAsync(png, ct) : [];
            return BootResult.Create(task, exit, log, frame);
        }
        finally { exclusive.Release(); }

        void CheckHost()
        {
            if (Inspect(true, memoryLimit()).Missing(task.Plan) is { } reason)
                throw new InvalidOperationException(reason);
        }
    }

    private async Task<BootResult> RunSessionAsync(string root, string release, string driver, Assignment task,
        string dir, Action<string> progress, CancellationToken ct)
    {
        var plan = task.Plan;
        progress($"启动测试 {plan.Session}");
        int exit = 0;
        try
        {
            if (plan.IsServer)
                await ServerRuntime.RunAsync(root, release, plan.Release.Sha256, dir, plan.Cases, HasConsent(), progress, ct);
            else if (plan.Session is "R04" or "R06" or "R07")
                await FaultCases.RunAsync(root, release, driver, task, dir, plan.Cases, HasConsent(), progress, ct,
                    controllerReplaysCases: true);
            else if (plan.IsNetwork)
                await NetworkCases.RunAsync(root, release, driver, task, dir, plan.Cases, HasConsent(), progress, ct,
                    controllerReplaysCases: true);
            else
            {
                await using var inputs = await ClientCases.PrepareAsync(dir, plan.Cases, ct);
                exit = await ForgeRuntime.LaunchAsync(root, release, driver, plan.Release.Sha256, dir, ct,
                    plan.Driver.Sha256, "smoke-" + ClientCases.DriverCase(plan.Cases), inputs.Url);
                if (exit == 0 && plan.Session == "settings")
                    exit = await ForgeRuntime.LaunchAsync(root, release, driver, plan.Release.Sha256, dir, ct,
                        plan.Driver.Sha256, "smoke-settings-restart", inputs.Url);
                ClientCases.Collect(dir, plan.Cases);
            }
        }
        catch (Exception e) when (!ct.IsCancellationRequested && Directory.Exists(Path.Combine(dir, "proof")))
        {
            progress("采集异常现场 " + e.Message);
            exit = -1;
        }
        progress("采集并打包本轮游戏证据");
        var bundle = ProofBundle.Pack(dir, task, exit, ct);
        if (exit == 0 && plan.NeedsServer && !ct.IsCancellationRequested)
            ServerRuntime.CleanTemporaryFiles(dir);
        return BootResult.Create(task, exit, "", []) with { Bundle = bundle };
    }

    private static void VerifyJars(string release, string driver, BootPlan plan)
    {
        using var mod = ZipFile.OpenRead(release);
        var core = mod.Entries.Single(entry => entry.FullName.StartsWith("META-INF/jarjar/ChatImageCode-", StringComparison.Ordinal)
            && entry.FullName.EndsWith(".jar", StringComparison.Ordinal));
        if (core.Length > 64 * 1024 * 1024) throw new InvalidDataException("核心库大小异常");
        using var stream = core.Open();
        if (Convert.ToHexStringLower(SHA256.HashData(stream)) != plan.CoreSha256 ||
            mod.GetEntry("io/github/kituin/chatimage/ChatImage.class") is null)
            throw new InvalidDataException("核心库与发行清单不符");
        using var probe = ZipFile.OpenRead(driver);
        if (probe.GetEntry("chatimage/tests/ChatImageTest.class") is null ||
            probe.GetEntry("chatimage/tests/ChatImageSmoke.class") is null ||
            probe.GetEntry("META-INF/mods.toml") is null)
            throw new InvalidDataException("测试驱动不完整");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong Total, Available, PageTotal, PageAvailable, VirtualTotal, VirtualAvailable, ExtendedAvailable;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus info);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
