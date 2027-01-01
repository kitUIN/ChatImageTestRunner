using System.Text.Json;
using Runner.Build;
using Runner.Core;
using Runner.Minecraft;

namespace Runner.Services.Compatibility;

public sealed record MatrixInputs(string Csv, string Manifest, string? Inventory = null, string? Drivers = null,
    string? Project = null);

public sealed record MatrixSettings(int MaxParallel = 8, int Retries = 1, int DiscoverySeconds = 45,
    int JobTimeoutSeconds = 3600, int IdleSeconds = 300, bool Strict = false, int CircuitLimit = 3, string Strategy = "balanced",
    bool RequireRemote = false)
{
    public void Validate()
    {
        if (Strategy is not ("balanced" or "fifo" or "pipeline") || CircuitLimit is < 1 or > 100 || MaxParallel is < 1 or > 256 || Retries is < 0 or > 10 || DiscoverySeconds is < 1 or > 86400 ||
            JobTimeoutSeconds is < 1 or > 86400 || IdleSeconds is < 1 or > 86400)
            throw new ArgumentException("并行上限为 1–256，重试次数为 0–10，等待和单项超时为 1–86400 秒");
    }
}

// A capability binds an item to its approved runtime. Local filesystem locations,
// process arguments and consent records are never taken from the plan.
public sealed record MatrixCapability(string ItemHash, string Fingerprint, bool BuiltIn,
    string? Addon = null, string? Core = null, string? Upstream = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? EnvironmentHash = null)
{
    internal bool ValidFor(MatrixItem item, string itemHash)
    {
        if (ItemHash != itemHash || !Protocol.IsSha(Fingerprint)) return false;
        if (!BuiltIn || MatrixForge.Supports(item)) return Addon == null && Core == null && Upstream == null;
        if (item.Case != "server" && !(item.Case == "mod-server" && item.Kind is "hybrid" or "native") &&
            !(item.Case == "K15" && item.Kind == "hybrid" && HybridCore.Plugin(item.Server, item.Minecraft, item.Build, item.Platform, "") != null) &&
            !(item.Case == "K14" && item.Kind == "native" && item.ServerTarget != "仅 ChatImage")) return false;
        if (item.Kind == "hybrid" && !HybridCore.Supports(item.Server, item.Minecraft, item.Build, item.Platform)
            && (item.Server != "Arclight" || !item.Platform.StartsWith("Forge ") || item.Minecraft == "1.16.5")) return false;
        bool extra = item.Kind == "native" && item.Case != "mod-server" && item.ServerTarget != "仅 ChatImage";
        return (extra ? Protocol.IsSha(Addon) : Addon == null) && (item.Kind == "plugin"
            ? Protocol.IsSha(Core) && Protocol.IsSha(Upstream) : Core == null && Upstream == null);
    }

    internal void Verify(MatrixItem item, string release, string challenge, byte[] bytes, string status)
    {
        if (bytes.Length is 0 or > 262144 || status is not ("PASS" or "PARTIAL") ||
            !ValidFor(item, Protocol.Digest(item)))
            throw new InvalidDataException("收据大小、状态或任务身份无效");
        if (!BuiltIn)
        {
            MatrixDrivers.VerifyReceipt(item, challenge, bytes, status, Fingerprint);
            return;
        }
        if (MatrixForge.Supports(item))
        {
            MatrixForge.Verify(item, challenge, bytes, status, Fingerprint);
            return;
        }

        var probe = Reconstruct(item, release);
        if (item.Case == "K14") probe.VerifyControls(bytes, status, challenge, Fingerprint);
        else probe.VerifyReceipt(bytes, status, challenge, Fingerprint);
    }

    internal LocalServerProbe Reconstruct(MatrixItem item, string release)
    {
        // Reconstruct expectations from the controller's frozen CSV and inspected
        // release. The remote machine does not supply a probe or any file paths.
        bool hybrid = item.Kind == "hybrid";
        bool dual = hybrid && item.Case == "server";
        var core = item.Case == "K15" ? HybridCore.Plugin(item.Server, item.Minecraft, item.Build, item.Platform, release) :
            hybrid ? HybridCore.Match(item.Server, item.Minecraft, item.Build, item.Platform, release) : null;
        var loader = hybrid ? core?.Loader ?? "forge" : item.Kind == "plugin" ? "bukkit" : item.Server.ToLowerInvariant();
        return new LocalServerProbe(loader, item.Minecraft, hybrid ? core?.LoaderVersion ?? item.Platform[6..] : item.Build,
            "", "", "", item.JarHashes[0], hybrid && item.Server == "Arclight", dual ? "" : null, dual ? item.JarHashes[1] : null,
            Addon == null ? null : new(item.ServerTarget[..item.ServerTarget.LastIndexOf(' ')], "", Addon),
            Core == null ? null : new(item.Server, release, Core, Upstream!), core, HybridPluginOnly: item.Case == "K15");
    }
}

public sealed partial class MatrixRuntime
{
    private readonly Dictionary<string, LocalServerProbe> probes = [];
    internal LocalServerProbe? ServerProbe(string id) => probes.GetValueOrDefault(id);
    private readonly MatrixDrivers? drivers;
    private readonly MatrixForge? forge;
    internal readonly Dictionary<string, MatrixCapability> Capabilities = [];
    internal readonly Dictionary<string, MatrixItem> Items;
    public MatrixPlan Plan { get; }
    public string Release { get; }
    public Dictionary<string, string> Missing { get; } = [];
    public int Ready => Capabilities.Count;
    public string ProfileHash => Protocol.Digest(Capabilities);

    public MatrixRuntime(MatrixInputs inputs, string? ids, bool serversOnly, CancellationToken ct)
    {
        var plan = MatrixPlan.Load(inputs.Csv, inputs.Manifest, ids, ct);
        Plan = serversOnly ? plan with { Items = plan.Items.Where(i => i.Case == "server").ToArray() } : plan;
        Release = new ReleaseCatalog(inputs.Manifest).ReleaseVersion;
        Items = Plan.Items.ToDictionary(i => i.Id);
        var installs = inputs.Inventory == null ? null :
            CompatPlan.Load(inputs.Csv, inputs.Manifest, inputs.Inventory,
                string.Join(',', plan.Items.Select(i => i.PlanId).Distinct()), ct);
        if (installs != null && (installs.PlanHash != plan.PlanHash || installs.ManifestHash != plan.ManifestHash) ||
            CompatPlan.Digest(inputs.Manifest) != plan.ManifestHash)
            throw new InvalidDataException("加载期间兼容计划或发行清单发生变化");
        var servers = installs?.Items.ToDictionary(i => i.Id);
        var fallback = Plan.Items.Where(i => i.Case == "mod-server" && i.Kind == "native" &&
            servers?.GetValueOrDefault(i.PlanId)?.Blocker != null).Select(i => i.PlanId).ToArray();
        if (fallback.Length > 0)
        {
            var singles = CompatPlan.Load(inputs.Csv, inputs.Manifest, inputs.Inventory!, string.Join(',', fallback), ct, true);
            if (singles.PlanHash != plan.PlanHash || singles.ManifestHash != plan.ManifestHash ||
                singles.InventoryHash != installs!.InventoryHash)
                throw new InvalidDataException("加载期间单装清单变化");
            foreach (var single in singles.Items) servers![single.Id + ".single"] = single;
        }
        if (inputs.Drivers != null) drivers = new(inputs.Drivers);
        if (inputs.Project != null) forge = new(inputs.Project, inputs.Manifest);
        foreach (var item in Plan.Items)
        {
            ct.ThrowIfCancellationRequested();
            if (item.Blocker != null) { Missing[item.Id] = item.Blocker; continue; }
            var server = servers?.GetValueOrDefault(item.PlanId);
            if (item.Case == "mod-server") server = servers?.GetValueOrDefault(item.PlanId + ".single") ?? server;
            string hash = Protocol.Digest(item);
            var plugin = item.Case == "K15" ? HybridCore.Plugin(item.Server,item.Minecraft,item.Build,item.Platform,Release) : null;
            if (server?.Probe is { } probe && (item.Case is "server" or "mod-server" ||
                item.Case == "K14" && probe.Addon != null || plugin != null))
            {
                string installed = server.InstallationHash!;
                if (item.Case == "mod-server")
                {
                    probe = probe with { PluginHash = null, PluginJar = null, Addon = null };
                    installed = probe.InspectInstallation(ct);
                }
                else if (item.Case == "K15")
                {
                    probe = (probe with { Hybrid = plugin }).AsHybridPlugin();
                    try { installed = probe.InspectInstallation(ct); }
                    catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        Missing[item.Id] = e.Message;
                        continue;
                    }
                }
                probes.Add(item.Id, probe);
                Capabilities.Add(item.Id, new(hash, installed, true, probe.Addon?.Sha256,
                    probe.Bukkit?.CoreHash, probe.Bukkit?.UpstreamHash));
            }
            else if (drivers?.Fingerprint(item) is { } driver)
                Capabilities.Add(item.Id, new(hash, driver, false));
            else if (forge?.Fingerprint(item) is { } baseline)
                Capabilities.Add(item.Id, new(hash, baseline, true));
            else
                Missing[item.Id] = item.Case is "server" or "mod-server"
                    ? server?.Blocker ?? "未配置专服运行环境或匹配驱动"
                    : drivers?.UnavailableReason(item) ?? $"缺少 {item.Layer} {item.Case} 的匹配驱动";
        }
    }

    internal static int Memory(MatrixItem item) => item.Layer switch { "L4" => 5632, "L2" => 3072, _ => 2560 };

    internal static bool Authorized(RunnerHost host, MatrixItem item) => item.Layer switch
    {
        "L2" => host.AllowClient,
        "L3" => host.AllowServer && host.EulaAccepted,
        "L4" => host.AllowClient && host.AllowServer && host.AllowNetwork && host.EulaAccepted,
        _ => false
    };

    private static async Task<MatrixReturn> ArchiveAsync(RunnerHost host, MatrixItem item, MatrixLease lease,
        MatrixReturn answer, Exception? error, CancellationToken ct)
    {
        string root = ManagedEnvironment.Workspace(host.DataDir, lease.Challenge);
        string? diagnostic = error == null ? null : MatrixArchive.Diagnosis(root, error);
        var stage = MatrixArchive.Stage(root, item, answer.Status == "PASS");
        void Cache(string folder)
        {
            var path = Path.Combine(host.DataDir,folder);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path,lease.Runtime.EnvironmentHash!), lease.Runtime.Fingerprint);
        }
        if (stage is "PREPARED" or "LAUNCH_VERIFIED" or "GAME_PASSED") Cache("prepared");
        if (stage is "LAUNCH_VERIFIED" or "GAME_PASSED") Cache("launched");
        var archive = MatrixArchive.Pack(host.DataDir, lease, root, diagnostic);
        if (lease.Node != "local")
            await host.UploadMatrixAsync(lease, archive.Sha256, MatrixArchive.PathFor(host.DataDir, lease), ct);
        if (answer.Status == "PASS")
        {
            try { await ManagedEnvironment.CleanAsync(host.DataDir,lease.Challenge); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"{lease.Id} 成功实例清理失败：{ex.Message}");
            }
        }
        return answer with { Diagnostic = diagnostic, Archive = archive, Stage = stage };
    }

    internal async Task<MatrixReturn> ExecuteAsync(RunnerHost host, MatrixLease lease, CancellationToken ct)
    {
        var item = Items[lease.Id];
        bool Allowed() => Authorized(host, item);
        try
        {
            if (!Allowed() || Capabilities[item.Id] != lease.Runtime)
                throw new UnauthorizedAccessException("执行权限或环境已变化");
            byte[] receipt;
            if (EnvironmentPack != null)
                receipt = await EnvironmentPack.RunAsync(host, item, lease, ct);
            else if (lease.Runtime.BuiltIn && MatrixForge.Supports(item))
                receipt = await forge!.RunAsync(host, item, lease.Challenge, ct);
            else if (lease.Runtime.BuiltIn)
            {
                string path = item.Case == "K14"
                    ? await probes[item.Id].RunControlsAsync(host.DataDir, Allowed, ct, lease.Runtime.Fingerprint, lease.Challenge)
                    : await probes[item.Id].RunAsync(host.DataDir, Allowed, ct,
                        expectedInstallation: lease.Runtime.Fingerprint, challenge: lease.Challenge);
                receipt = await File.ReadAllBytesAsync(path, ct);
            }
            else receipt = await drivers!.RunAsync(item, lease.Challenge, host.DataDir, ct);
            ct.ThrowIfCancellationRequested();
            using var doc = JsonDocument.Parse(receipt, new() { AllowDuplicateProperties = false });
            string status = doc.RootElement.GetProperty("status").GetString() ?? "";
            lease.Runtime.Verify(item, Release, lease.Challenge, receipt, status);
            var answer = new MatrixReturn(status, status == "PASS" ? "收据复核通过" : "驱动仅取得部分证据", receipt);
            return EnvironmentPack == null ? answer : await ArchiveAsync(host, item, lease, answer, null, ct);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            string status = ct.IsCancellationRequested ? "CANCELLED" :
                e.GetBaseException() is UnauthorizedAccessException ? "BLOCKED" : "FAIL";
            var detail = e.Message.ReplaceLineEndings(" ");
            Console.Error.WriteLine($"{item.Id} {status} {detail}");
            if (EnvironmentPack != null && !ct.IsCancellationRequested)
            {
                try { return await ArchiveAsync(host, item, lease, new(status, detail), e, ct); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    return new("FAIL", "归档证据失败 " + ex.GetBaseException().Message, Diagnostic: detail);
                }
            }
            // Keep original diagnostics local and send a bounded, redacted excerpt.
            if (lease.Node != "local")
            {
                string path = Path.Combine(host.DataDir, "matrix-errors");
                Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path, lease.Challenge + ".txt"), e.ToString());
                var root = Path.Combine(host.DataDir, "instances", "driver-" + lease.Challenge);
                return new(status, detail[..Math.Min(detail.Length, 1024)], Diagnostic: MatrixArchive.Diagnosis(root,e));
            }
            return new(status, detail[..Math.Min(detail.Length, 1024)]);
        }
    }
}
