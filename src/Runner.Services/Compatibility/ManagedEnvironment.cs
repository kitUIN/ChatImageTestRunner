using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Runner.Core;
using Runner.Minecraft;
using Runner.Worker;

namespace Runner.Services.Compatibility;

public sealed record ManagedPlan(int Version, string Name, string[] Items,
    Dictionary<string, string>? Artifacts = null, string? ReuseBatch = null,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, string>? Products = null,
    [property: JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] string? CsvSha256 = null)
{
    public static ManagedPlan Read(string path)
    {
        if (new FileInfo(path).Length is 0 or > 1048576) throw new InvalidDataException("计划大小无效");
        var plan = Protocol.Decode<ManagedPlan>(File.ReadAllText(path));
        if (plan.Version != 2 || string.IsNullOrWhiteSpace(plan.Name) || plan.Name.Length > 128 ||
            plan.Items.Length is 0 or > 4096 || plan.Items.Any(i => i == null ||
                !Regex.IsMatch(i, @"\A[A-Z][A-Z0-9]{1,31}(?:\.[A-Za-z0-9_-]+){0,3}\z")) ||
            plan.Items.Distinct(StringComparer.OrdinalIgnoreCase).Count() != plan.Items.Length ||
            plan.Artifacts?.Any(k => !Regex.IsMatch(k.Key, @"\A[A-Z][A-Z0-9]{1,31}\z") || !Protocol.IsSha(k.Value)) == true ||
            plan.Products?.Any(k => !Regex.IsMatch(k.Key, @"\AChatImage-[A-Za-z0-9+_.-]+\.jar\z") || !Protocol.IsSha(k.Value)) == true ||
            plan.CsvSha256 != null && !Protocol.IsSha(plan.CsvSha256) ||
            plan.ReuseBatch != null && (!Guid.TryParseExact(plan.ReuseBatch, "N", out _) || plan.ReuseBatch != plan.ReuseBatch.ToLowerInvariant()))
            throw new InvalidDataException("无效的 v2 计划、分项编号或成品摘要");
        return plan;
    }
}

public sealed record PreflightItem(string Id, string Stage, bool Cached, string? Blocker, int? Longest = null);
internal sealed record Profile(Artifact Files, int Java, string? Core = null, string? Upstream = null,
    string? Installation = null, string? Addon = null, string? AddonFile = null, string? Driver = null);
internal sealed record EnvironmentIndex(int Version, string Release, string Csv, string Manifest,
    Dictionary<string, Profile> Profiles);
internal sealed record EnvironmentOffer(string Batch, Artifact Catalog, MatrixPlan Plan, string Adapter, CatalogApproval? Approval = null, bool Audit = false);

public sealed partial class MatrixRuntime
{
    public bool CanReuse(MatrixRow row) => row.Status == "PASS" && !row.Unstable && row.Archive != null &&
        row.Lease?.Runtime.EnvironmentHash != null && Capabilities.TryGetValue(row.Id, out var cap) && row.Lease.Runtime == cap;

    public async Task<int> ReplayAsync(string dataDir, MatrixResult result, CancellationToken ct)
    {
        var pack = EnvironmentPack ?? throw new InvalidOperationException("未配置环境目录");
        int count = 0;
        foreach (var row in result.Rows.Where(r => r.Lease?.Runtime.BuiltIn==false && (r.Status=="PASS" ||
                     r.Status=="PARTIAL" && Items.TryGetValue(r.Id,out var task) && ManagedCatalog.Reports(task))))
        {
            var lease = row.Lease!;
            if (!Items.TryGetValue(row.Id,out var item) || Protocol.Digest(item) != lease.Runtime.ItemHash ||
                pack.Index.Profiles[row.Id].Files.Sha256 != lease.Runtime.EnvironmentHash)
                throw new InvalidDataException("重放环境与原始运行不同");
            var id = Guid.NewGuid().ToString("N");
            var root = ManagedEnvironment.Workspace(dataDir,id);
            Directory.CreateDirectory(root);
            await pack.PrepareAsync(dataDir,root,item,pack.Index.Profiles[item.Id],ct,true);
            await MatrixDrivers.ReplayManagedAsync(root,MatrixArchive.PathFor(dataDir,lease),ct,item);
            await ManagedEnvironment.CleanAsync(dataDir,id);
            if (row.Status=="PASS") ++count;
        }
        return count;
    }

    public async Task<PreflightItem[]> PreflightAsync(RunnerHost host, bool launch, bool fresh, CancellationToken ct)
    {
        var pack = EnvironmentPack ?? throw new InvalidOperationException("需要托管资源目录");
        ManagedEnvironment.RecoverPermissions(host.DataDir);
        var agent = new MatrixAgent(host, this, "local", 1, (_,_) => throw new InvalidOperationException());
        var results = new List<PreflightItem>();
        var sampler = new CompatSampler(host.DataDir);
        await Task.Delay(250,ct);
        foreach (var item in Plan.Items)
        {
            if (agent.Blocker(item) is { } why) { results.Add(new(item.Id,"BLOCKED",false,why)); continue; }
            var sample = sampler.Read();
            var budget = host.Budget;
            var limited = budget.Limit(item,sample,0,1,0,Math.Min(host.MemoryLimitMb,sample.FreeMb-budget.ReserveMemory),
                sample.DiskMb-budget.ReserveDisk);
            if (limited != null) { results.Add(new(item.Id,"BLOCKED",false,limited)); continue; }
            var lease = new MatrixLease(Guid.NewGuid().ToString("N"),item.Id,"local",1,Guid.NewGuid().ToString("N"),Capabilities[item.Id]);
            var root = ManagedEnvironment.Workspace(host.DataDir, lease.Challenge);
            var marker = Path.Combine(host.DataDir,"launched",lease.Runtime.EnvironmentHash!);
            var cached = launch && !fresh && File.Exists(marker) && File.ReadAllText(marker)==lease.Runtime.Fingerprint;
            try
            {
                using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback,0)) listener.Start();
                await pack.RunAsync(host,item,lease,ct,launch && !cached);
                var files = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root,"files.json")));
                using (files)
                    results.Add(new(item.Id,launch ? "LAUNCH_VERIFIED" : "PREPARED",cached,null,
                        files.RootElement.GetProperty("longest").GetInt32()));
                if (launch && !cached)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
                    File.WriteAllText(marker, lease.Runtime.Fingerprint);
                }
                await ManagedEnvironment.CleanAsync(host.DataDir,lease.Challenge);
            }
            catch (Exception e) when (e is not OutOfMemoryException && !ct.IsCancellationRequested)
            {
                results.Add(new(item.Id,"BLOCKED",false,MatrixArchive.Diagnosis(root,e)));
            }
        }
        return results.ToArray();
    }

    internal ManagedEnvironment? EnvironmentPack { get; }
    internal string? Ticket { get; private set; }
    internal string? ReuseBatch { get; }

    public static MatrixRuntime Open(ManagedPlan request, string catalog, CancellationToken ct,
        string? distribution = null, bool loopback = false, string? ticket = null, bool replayOnly = false)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(catalog))!;
        var plan = Resolve(request, Path.Combine(folder, "matrix.csv"), Path.Combine(folder, "release.json"), ct);
        var pack = ManagedEnvironment.Open(catalog, plan, distribution, loopback, replayOnly);
        return new MatrixRuntime(plan, pack, request.ReuseBatch) { Ticket = ticket };
    }

    internal static MatrixPlan Resolve(ManagedPlan request, string csv, string manifest, CancellationToken ct)
    {
        // Resolve only requested rows and their sibling deployment prerequisites.
        var plan = MatrixPlan.Load(csv, manifest,
            string.Join(',',request.Items.Select(i=>i.Split('.')[0]).Distinct()),ct);
        plan = MatrixPlan.WithNativeExtensions(plan, request.Items);
        plan = NativePlan.AddClientVariants(plan, request.Items);
        if (request.CsvSha256 != null && request.CsvSha256 != plan.PlanHash)
            throw new InvalidDataException("兼容计划与冻结的 CSV 摘要不符");
        var wanted = request.Items.ToHashSet(StringComparer.Ordinal);
        foreach (var item in plan.Items.Where(i => wanted.Contains(i.Id)))
            foreach (var required in Prerequisites(item)) wanted.Add(required);
        plan = plan with { Items = plan.Items.Where(i => wanted.Remove(i.Id)).ToArray() };
        if (wanted.Count != 0) throw new ArgumentException("计划中没有 " + string.Join(", ",wanted));
        if (request.Products != null)
        {
            var expected = ProductPins(plan.Items);
            if (expected.Count != request.Products.Count || expected.Any(p => request.Products.GetValueOrDefault(p.Key) != p.Value))
                throw new InvalidDataException("冻结成品集合缺失或 SHA-256 已变化");
        }
        foreach (var (id, sha) in request.Artifacts ?? [])
        {
            var hashes = plan.Items.Where(i => i.Client == id || i.PlanId == id)
                .Select(i => i.Client == id ? i.JarHashes.Last() : i.JarHashes.First()).Distinct().ToArray();
            if (hashes.Length != 1 || hashes[0] != sha)
                throw new InvalidDataException($"{id} 成品未选中或 SHA-256 不符");
        }
        return plan;
    }

    internal static Dictionary<string,string> ProductPins(IEnumerable<MatrixItem> items) =>
        items.SelectMany(i => i.Jars.Zip(i.JarHashes)).GroupBy(p=>p.First)
            .ToDictionary(g=>g.Key,g=>g.Select(p=>p.Second).Distinct().Single());

    internal static string[] Prerequisites(MatrixItem item)
    {
        if (item.Layer != "L4" || item.Case == "K13") return [];
        if (ManagedCatalog.Reports(item) || ManagedCatalog.Styled(item)) return [item.PlanId+".mod-server",item.PlanId];
        if (item.Kind == "hybrid")
            return item.Case == "K18" ? [item.PlanId+".mod-server", item.PlanId] :
                [item.Deployment == "plugin" ? item.PlanId+".K15" : item.PlanId+".mod-server"];
        if (item.Kind == "native" && item.Deployment == "mod" && item.ServerTarget != "仅 ChatImage")
            return [item.PlanId+".mod-server"];
        return [item.PlanId];
    }

    internal MatrixRuntime(MatrixPlan plan, ManagedEnvironment pack, string? reuseBatch = null)
    {
        EnvironmentPack = pack;
        ReuseBatch = reuseBatch;
        Plan = plan;
        Release = pack.Index.Release;
        Items = plan.Items.ToDictionary(i => i.Id);
        foreach (var item in plan.Items)
        {
            if (item.Blocker != null) Missing[item.Id] = item.Blocker;
            else if (pack.Capability(item) is { } cap) Capabilities[item.Id] = cap;
            else Missing[item.Id] = ManagedEnvironment.DriverStatus(item);
        }
    }
}

// Trust is local. The operator pins the catalog, the catalog pins the complete tree,
// and the only adapter that can launch it is embedded in the running executable.
internal sealed class ManagedEnvironment
{
    private sealed class DiskSource(string root) : ILocalObjectSource
    {
        private readonly VerifiedCache files = new(root);
        public string Location(string sha256) => Protocol.IsSha(sha256) ? files.Location(sha256) :
            throw new InvalidDataException("资源编号错误");

        public Task<Reply> ExchangeAsync(Request request, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> OpenAsync(string sha256, long offset, CancellationToken ct)
        {
            var file = File.OpenRead(Location(sha256));
            file.Position = offset;
            return Task.FromResult<Stream>(file);
        }
    }

    internal static readonly Dictionary<string, byte[]> LegacyAdapter = LoadAdapter("K16.");
    // Exact prior signed adapter sets, accepted exclusively for offline replay.
    internal const string LegacyHash = "0f0901f96367799619eb06be09753bfde5f6833b52de7eec13aecaea4a82316b";
    internal const string PreviousBaseHash = "0d2e1a6b6381ff0308ad6063149d8c011babefe6beca2633fdd50961d06db777";
    internal const string PreviousHash = "b25d17b62846c530f73d322925397ff083888f7ffaeb7c82792707d218051ab5";
    private bool previousReplay;
    internal static readonly string K16Hash = Protocol.Digest(LegacyAdapter.Select(k => new { k.Key, hash = Protocol.Hash(k.Value) }));
    // The catalog signature and the update handshake bind the complete new adapter on both nodes.
    internal static readonly Dictionary<string, byte[]> BaseAdapter = LegacyAdapter.Concat(LoadAdapter("L2A.")).ToDictionary();
    internal static readonly string BaseHash = Protocol.Digest(BaseAdapter.Select(k => new { k.Key, hash = Protocol.Hash(k.Value) }));
    internal static readonly Dictionary<string, byte[]> Adapter = BaseAdapter.Concat(LoadAdapter("R26.")).ToDictionary();
    internal static readonly string AdapterHash = Protocol.Digest(Adapter.Select(k => new { k.Key, hash = Protocol.Hash(k.Value) }));
    internal static bool NeedsRoster(MatrixItem? item)
    {
        if (item is not { Layer: "L4", Controls.Length: 0, Client: not null }) return false;
        if ((item.Client, item.Minecraft, item.ClientLoader, item.ClientBuild) is not
            (("V28", "26.3", "Fabric", "0.20.1") or ("V58", "26.3", "NeoForge", "26.3.0.119") or
             ("V29", "26.4", "Fabric", "0.20.1") or ("V30", "26.4.1", "Fabric", "0.20.1"))) return false;
        if (item.Id != $"{item.PlanId}.{item.Case}.{item.Client}") return false;
        return item is { Kind: "plugin", Case: "K16", Deployment: "plugin", PlanId: "P30",
                   Minecraft: "26.3", Server: "Paper", Build: "#278" }
            || item is { Kind: "native", Deployment: "mod", Case: "network" or "network-full" or
                    "R02" or "R03" or "R04" or "R05" or "R06" or "R07" } &&
                item.PlanId == item.Client && item.Server == item.ClientLoader && item.Build == item.ClientBuild;
    }

    private static Dictionary<string, byte[]> LoadAdapter(string prefix)
    {
        var assembly = typeof(ManagedEnvironment).Assembly;
        return assembly.GetManifestResourceNames().Where(n => n.StartsWith(prefix, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToDictionary(n => n[4..], n =>
            {
                using var source = assembly.GetManifestResourceStream(n)!;
                using var bytes = new MemoryStream();
                source.CopyTo(bytes);
                return bytes.ToArray();
            });
    }

    private readonly string? catalog;
    private readonly IWorkSource source;
    private readonly SemaphoreSlim sync = new(1, 1);
    private readonly Dictionary<string, HashSet<string>> files = [];
    private readonly HashSet<string>? allowed;
    internal CatalogApproval? Approval { get; private set; }
    internal Artifact Identity { get; }
    internal EnvironmentIndex Index { get; }

    private ManagedEnvironment(byte[] bytes, MatrixPlan plan, IWorkSource source, string? catalog = null,
        HashSet<string>? allowed = null)
    {
        Index = Protocol.Decode<EnvironmentIndex>(Encoding.UTF8.GetString(bytes));
        if (Index.Version != 1 || Index.Csv != plan.PlanHash || Index.Manifest != plan.ManifestHash ||
            Index.Profiles.Count > 10000 || !Adapter.ContainsKey("driver.py"))
            throw new InvalidDataException("环境目录、适配器与矩阵版本不一致");
        Identity = new(Protocol.Hash(bytes), bytes.Length);
        this.catalog = catalog;
        this.source = source;
        this.allowed = allowed;
    }

    internal static ManagedEnvironment Open(string catalog, MatrixPlan plan, string? distribution, bool loopback, bool replayOnly=false)
    {
        catalog = Path.GetFullPath(catalog);
        if (new FileInfo(catalog).Length is <= 0 or > 4194304 || new Uri(catalog).IsUnc)
            throw new InvalidDataException("需要可信本地环境目录");
        string root = Path.Combine(Path.GetDirectoryName(catalog)!, "objects");
        var pack = new ManagedEnvironment(File.ReadAllBytes(catalog), plan, new DiskSource(root), catalog,
            loopback ? null : distribution == null ? [] : File.ReadAllLines(distribution).ToHashSet());
        if (File.Exists(catalog + ".approval"))
        {
            var approval = Protocol.Decode<CatalogApproval>(File.ReadAllText(catalog + ".approval"));
            bool legacy = replayOnly && approval.Grant.Adapter == LegacyHash &&
                pack.Index.Profiles.Values.All(p=>p.Driver==null) && plan.Items.All(i=>i.Kind=="plugin" && i.Case is "K16" or "server");
            pack.previousReplay = legacy || replayOnly && approval.Grant.Adapter == PreviousHash;
            CatalogTrust.Validate(approval, Protocol.Hash(approval.PublicKey), pack.Identity.Sha256,
                legacy ? LegacyHash : pack.previousReplay ? PreviousHash : AdapterHash);
            pack.Approval = approval;
        }
        // Shared JDKs, Python, and game assets occur in hundreds of profiles.
        // Check file presence once per open, but compare each reference with that measured size.
        var sizes = new Dictionary<string, (long Size, string Sha)>(StringComparer.Ordinal);
        foreach (var item in plan.Items)
        {
            if (pack.Capability(item) == null) continue;
            var profile = pack.Index.Profiles[item.Id];
            var list = ReadFiles(Path.Combine(root, profile.Files.Sha256), profile, item);
            // Keep permissions separate per item, but share the canonical digest strings.
            var hashes = pack.files[item.Id] = new(StringComparer.Ordinal) { profile.Files.Sha256 };
            // Only the non-executable inventory itself is discoverable outside an active lease.
            foreach (var entry in list)
            {
                if (!sizes.TryGetValue(entry.Sha256, out var asset))
                {
                    var file = new FileInfo(Path.Combine(root, entry.Sha256));
                    asset = (file.Exists ? file.Length : -1, entry.Sha256);
                    sizes.Add(entry.Sha256, asset);
                }
                hashes.Add(asset.Sha);
                if (asset.Size != entry.Size)
                    throw new InvalidDataException($"{item.Id} 资源库缺少 {entry.Path}，请重新导入");
            }
        }
        return pack;
    }

    internal static async Task<ManagedEnvironment> ReceiveAsync(string dir, EnvironmentOffer offer, string trust,
        IWorkSource source, CancellationToken ct)
    {
        if (!Protocol.IsSha(trust) || offer.Catalog.Sha256 != trust || offer.Catalog.Size is <= 0 or > 4194304 ||
            offer.Adapter != AdapterHash) throw new InvalidDataException("主节点资源目录未获本机信任或驱动版本不同");
        var cache = new VerifiedCache(Path.Combine(dir, "objects"));
        await cache.PopulateAsync([new(trust, trust, offer.Catalog.Size)], source, _ => { }, ct);
        return new(await File.ReadAllBytesAsync(cache.Location(trust), ct), offer.Plan, source);
    }

    internal string? Find(string sha, IEnumerable<string> active)
    {
        if (catalog == null || !Protocol.IsSha(sha)) return null;
        if (sha == Identity.Sha256) return catalog;
        if (sha == Approval?.Grant.Update?.Sha256) return Path.Combine(Path.GetDirectoryName(catalog)!, "objects", sha);
        foreach (var id in active)
            if (files.TryGetValue(id, out var profile) && profile.Contains(sha) &&
                (allowed == null || allowed.Contains(sha) || Index.Profiles[id].Files.Sha256 == sha))
                return Path.Combine(Path.GetDirectoryName(catalog)!, "objects", sha);
        return null;
    }

    // A discovery session has no leases. Expose manifests and an explicitly offered
    // signed update only, even if the controller was given a distribution allowlist.
    internal string? InventoryFile(string sha, bool offerUpdate)
    {
        if (catalog == null || !Protocol.IsSha(sha)) return null;
        if (sha == Identity.Sha256) return catalog;
        if (offerUpdate && sha == Approval?.Grant.Update?.Sha256 ||
            files.Keys.Any(id => Index.Profiles[id].Files.Sha256 == sha))
            return Path.Combine(Path.GetDirectoryName(catalog)!, "objects", sha);
        return null;
    }

    internal bool CanSupply(string sha) => (allowed == null || allowed.Contains(sha)) &&
        files.Values.Any(profile => profile.Contains(sha));

    internal static string DriverStatus(MatrixItem item)
    {
        bool supported = ManagedCatalog.SupportsExtra(item) || ManagedCatalog.SupportsSolo(item) || ManagedCatalog.SupportsFabric(item) || ManagedCatalog.SupportsNetwork(item) || item switch {
            { Kind:"plugin", Case:"server" or "K16" } => true,
            { Kind:"native", Layer:"L3" } => true,
            { Kind:"hybrid", Layer:"L3" } => HybridCore.Plugin(item.Server,item.Minecraft,item.Build,item.Platform,"") != null,
            _ => false
        };
        string detail = item switch {
            {PlanId:"V04" or "V37",Case:"K03"} => "NCR 的原配置 demandOnClient=true，与专服单装计划冲突，不能自行变更客户端要求",
            {PlanId:"V35" or "V42",Case:"K03"} => "保留 NCR 消息转换及状态两种证据，缺失 preventsChatReports 不能算保护生效",
            {PlanId:"V03", Case:"K01" or "K08"} => "原组合缺 Cloth Config，附加依赖结果不能抵扣",
            {PlanId:"V13" or "V15" or "V17", Case:"K01" or "K08"} => "原 YACL 构建与运行版本需独立核对，保留原始依赖阻塞",
            {Kind:"hybrid", Case:"network" or "K16" or "K18"} =>
                $"需要 {item.Minecraft} {item.Platform} 精确双端安装、逐次世界帧及 HyObserver 频道锁",
            {Kind:"native", Case:"network"} => $"需要 {item.Minecraft} {item.Platform} {item.Build} 客户端、联机观察器和同版单装环境",
            {Kind:"plugin",Case:"K13" or "K17"} => $"需要 {item.Minecraft} {item.ClientLoader} {item.ClientBuild} 真实绑定、无频道、前缀与取消后恢复观察器",
            {Kind:"hybrid",Case:"K17"} => $"需要 TrChat 2.5.2 和 PlaceholderAPI 2.12.3 的 {item.Deployment} 提供方事件与独立对照",
            {Case:"K01"} => $"需要独立目标功能及聊天输入观察器，目标为 {item.ClientTarget}",
            {Case:"K02"} => "需要精确的接收端头像、换行、命中位置与取图计数",
            {Case:"K03"} => "需要 NCR 单装/共装的消息处理与双向传输、断点重连联动证据",
            {Case:"K04"} => "需要目标模组样式、可点击后缀及组件边界开关的独立对照",
            {Case:"K05"} => "需要真实 Mod Menu 配置按钮、返回、重启和保存尺寸观察器",
            {Case:"K06"} => "需要 tellraw 及成书两条 show_text 预览、提示和翻页对照",
            {Case:"K08", PlanId:"V02" or "V03" or "V04" or "V05"} => "锁定包中未找到 Chat Patches 搜索控件，不能将其视为已测或自动豁免",
            {Case:"K08"} => "需要历史搜索、清除、跨世界恢复、重排及 A/B/A 纹理释放与恢复对照",
            {Case:"K09"} => "需要 Modern UI 输入选区、拖放、Tab、草稿删除及缩放观察器",
            {Case:"K10"} => "需要活动渲染器、原始帧、淘汰和恢复后纹理身份",
            {Case:"K11"} => "需要匹配着色器、同场景开关对照和真实渲染后端状态",
            {Case:"K12"} => "需要同一轮内头像及历史功能和双向长消息、分片预览证据",
            {Case:"single"} => "需要指定加载器的独立客户端进世界、绑定及媒体观察器",
            _ => $"需要 {item.Kind} {item.Layer} {item.Case} 的精确托管安装"
        };
        return $"{(supported ? "NOT_INSTALLED" : "NOT_IMPLEMENTED")} {item.Id} {detail}";
    }

    internal MatrixCapability? Capability(MatrixItem item)
    {
        if (item.Blocker != null || !Index.Profiles.TryGetValue(item.Id, out var p)) return null;
        p.Files.Validate();
        var hash = Protocol.Digest(item);
        if (item.Layer == "L3" && Protocol.IsSha(p.Installation) &&
            (item.Kind == "plugin" && p.Driver == null || p.Driver == "server-v1"))
        {
            var capability = new MatrixCapability(hash, p.Installation!, true, p.Addon, p.Core, p.Upstream, p.Files.Sha256);
            if (!capability.ValidFor(item, hash) || (p.Addon == null) != (p.AddonFile == null) ||
                p.AddonFile != null && !Regex.IsMatch(p.AddonFile, @"\A[A-Za-z0-9+_.-]+\.jar\z") ||
                capability.Reconstruct(item, Index.Release).JavaMajor != p.Java)
                throw new InvalidDataException($"{item.Id} 专服部署、JDK 或第三方模组不符");
            return capability;
        }
        if (ManagedCatalog.SupportsExtra(item) && p.Driver=="native-extra-v1" ||
            ManagedCatalog.SupportsSolo(item) && p.Driver=="native-solo-v1" ||
            ManagedCatalog.SupportsFabric(item) && p.Driver=="fabric-"+item.Case ||
            ManagedCatalog.SupportsNetwork(item) && p.Driver=="network-v1")
            return new(hash, Protocol.Digest(new { p.Files,AdapterHash=DriverHash(item, false),p.Driver }),false,EnvironmentHash:p.Files.Sha256);
        return item is { Kind: "plugin", Case:"K16" } && p.Driver == null
            ? new(hash, Protocol.Digest(new { p.Files, AdapterHash=DriverHash(item, true) }), false, EnvironmentHash: p.Files.Sha256) : null;
    }

    private string DriverHash(MatrixItem item, bool k16) => NeedsRoster(item)
        ? (previousReplay ? PreviousHash : AdapterHash)
        : k16 ? (previousReplay ? LegacyHash : K16Hash) : (previousReplay ? PreviousBaseHash : BaseHash);

    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

    private static bool ValidPath(string path)
    {
        if (path.Length > 230) return false;
        var value = path.AsSpan();
        foreach (var range in value.Split('/'))
        {
            var s = value[range];
            if (s is "" or "." or ".." || s.Contains('\\') || s.Contains(':') || s[^1] is '.' or ' ' ||
                s.IndexOfAny(InvalidNameChars) != -1 ||
                Regex.IsMatch(s, @"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase) ||
                s.Equals("eula.txt", StringComparison.OrdinalIgnoreCase) || s.Equals("eula.json", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }


    private static RuntimeFile[] ReadFiles(string path, Profile p, MatrixItem item)
    {
        if (p.Files.Size > 16777216 || new FileInfo(path).Length != p.Files.Size || CompatPlan.Digest(path) != p.Files.Sha256)
            throw new InvalidDataException("环境清单 SHA-256 或长度不符");
        using var input = File.OpenRead(path);
        var list = JsonSerializer.Deserialize<RuntimeFile[]>(input, Protocol.Json)
            ?? throw new InvalidDataException("缺少消息正文");
        if (list.Length is 0 or > 100000) throw new InvalidDataException("环境清单数量异常");
        var names = new Dictionary<string, string>(list.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var file in list)
        {
            if (!Protocol.IsSha(file.Sha256) || file.Size is < 0 or > 1073741824 ||
                file.Size == 0 && file.Sha256 != Protocol.Hash([]) || !names.TryAdd(file.Path, file.Sha256) ||
                !ValidPath(file.Path))
                throw new InvalidDataException("环境文件名或摘要无效 " + file.Path);
        }
        foreach (var (jar, sha) in item.Jars.Zip(item.JarHashes))
            if (!Regex.IsMatch(jar, @"\A[A-Za-z0-9+_.-]+\.jar\z") || names.GetValueOrDefault("mods/"+jar) != sha)
                throw new InvalidDataException("清单与成品不符 " + jar);
        if (p.Addon != null && names.GetValueOrDefault("addon/"+p.AddonFile) != p.Addon)
            throw new InvalidDataException("清单与专服第三方模组不符");
        if (ManagedCatalog.SupportsExtra(item)) ManagedCatalog.ValidateExtra(item, p.Java, names);
        if (ManagedCatalog.SupportsSolo(item)) ManagedCatalog.ValidateSolo(item, p.Java, names);
        if (ManagedCatalog.SupportsFabric(item) && (!names.ContainsKey("py/python.exe") || !names.ContainsKey("client.json") ||
            !names.ContainsKey("game/client.jar") || !names.ContainsKey("observer.jar") ||
            !names.ContainsKey($"j{p.Java}/bin/java.exe") ||
            item.Case == "single-minimal" && names.Keys.Any(n => n.StartsWith("api/", StringComparison.OrdinalIgnoreCase)) ||
            names.Keys.Count(n=>n.StartsWith("addon/",StringComparison.OrdinalIgnoreCase)) != (item.Case is "single" or "single-minimal"?0:
            ManagedCatalog.Menu(item)?2:ManagedCatalog.History(item)?ManagedCatalog.HistoryAddons(item).Count:
            ManagedCatalog.Renderer(item)?item.PlanId=="V24"?1:2:ManagedCatalog.Controls[item.PlanId].Addons.Count)))
            throw new InvalidDataException("客户端环境不完整");
        if(ManagedCatalog.Menu(item))
        {
            var expected=ManagedCatalog.RenderPins(item.PlanId);
            if(names.GetValueOrDefault("observer.jar")!=expected.Single || names.GetValueOrDefault("visual.jar")!=expected.Visual ||
               names.GetValueOrDefault("addon/modmenu-15.0.2.jar")!="87a802ef196cae3bf94a6dd611e5b3cb7c94930fdaf27e9399e11931093ac7cd" ||
               names.GetValueOrDefault("addon/placeholder-api-2.7.2+1.21.8.jar")!="abc5676e95c2432662b858bd92def936c8dd41bca692864b39f32cc0013d63ac")
                throw new InvalidDataException("Mod Menu、前置或观察器版本不符");
        }
        if(ManagedCatalog.History(item))
        {
            var expected=ManagedCatalog.RenderPins(item.PlanId);
            if(names.GetValueOrDefault("observer.jar")!=expected.Single || names.GetValueOrDefault("visual.jar")!=expected.Visual ||
               ManagedCatalog.HistoryAddons(item).Any(pair=>names.GetValueOrDefault("addon/"+pair.Key)!=pair.Value))
                throw new InvalidDataException("Chat Patches 历史对照与观察器不匹配");
        }
        if(ManagedCatalog.Renderer(item))
        {
            var expected=ManagedCatalog.RenderPins(item.PlanId);
            if(names.GetValueOrDefault("observer.jar")!=expected.Single || names.GetValueOrDefault("visual.jar")!=expected.Visual ||
               names.GetValueOrDefault("addon/sodium-fabric-0.7.3+mc1.21.10.jar")!="b0bcfa324fa6acf8934b7bd5ad1946e5a003aab86f877d2a64af220fe284b683" ||
               item.PlanId=="V25" && (names.GetValueOrDefault("NeutralV25.zip")!=ManagedCatalog.ShaderPack ||
               names.GetValueOrDefault("addon/iris-fabric-1.9.7+mc1.21.10.jar")!="2b207f51cd91f2b4928597e80f90346dec4821772d8df008d0a6b42971add7ea"))
                throw new InvalidDataException("渲染器、观察器或着色器不匹配");
        }
        if (item.Case=="K01" && ManagedCatalog.Controls.TryGetValue(item.PlanId,out var control) &&
            (names["observer.jar"]!=control.Sha || control.Addons.Any(pair=>names.GetValueOrDefault("addon/"+pair.Key)!=pair.Value)))
            throw new InvalidDataException("K01 托管观察器或对照组摘要不同");
        if (ManagedCatalog.SupportsNetwork(item) &&
            (!names.ContainsKey("py/python.exe") || !names.ContainsKey("client.json") ||
            !names.ContainsKey("network.json") || !names.ContainsKey("observer.jar") ||
            !names.ContainsKey($"j{p.Java}/bin/java.exe") || !names.ContainsKey("server-jdk/bin/java.exe") ||
            item.Kind=="hybrid" && !names.ContainsKey("server/HyObserver.jar")))
            throw new InvalidDataException("真实双客户端网络环境不完整");
        string expectedObserver=item.Client switch {
            "V09"=>"14731a00c42dad01d8c236cf87534d5858a3d0cfcb302c0f976125b4b47e6529",
            "V41" when item.Kind=="hybrid"=>"b341d3cc2c280a1094b80b05c20b28c3617dd36fa0d2b6514963eed942ff5df4",
            "V41"=>"ca11833d3ab36207f9026906fc27c6d09d892d69252cc1a66fe0674628592cd7",
            _=>"78e27fbeeed54a2caefceb5fb3eefcb2859679d40182d6ae9613981dcb44c475"
        };
        if (ManagedCatalog.SupportsChatPlugin(item) &&
            (names.GetValueOrDefault("observer.jar")!= expectedObserver ||
             names.GetValueOrDefault("partner/CIChatAudit.jar")!="ee9f587da5546109aa5b84f7df380b0dd20049d2ea3d1416f39c416560b3ad5e"))
            throw new InvalidDataException("未安装指定的无频道与聊天插件观察器");
        if (ManagedCatalog.Reports(item))
        {
            var ncr=ManagedCatalog.Ncr[item.PlanId];
            if(names.GetValueOrDefault("standalone.jar")!=ncr.Sha256 ||
               names.GetValueOrDefault("addon/"+ncr.File)!=ncr.Addon)
                throw new InvalidDataException("NCR 的模组或独立对照不符");
        }
        if(ManagedCatalog.Styled(item))
        {
            var style=ManagedCatalog.Styles[item.PlanId];
            if(names.GetValueOrDefault("style-visual.jar")!=style.Visual || names.GetValueOrDefault("style-control.jar")!=style.Control ||
               names.GetValueOrDefault("addon/"+style.File)!=style.Addon)
                throw new InvalidDataException("Styled Chat 观察器或目标版本不符");
        }
        if(ManagedCatalog.Heads(item) && ManagedCatalog.HeadFiles.Any(p=>names.GetValueOrDefault(p.Key)!=p.Value))
            throw new InvalidDataException("头像观察器或目标模组与本机锁不符");
        return list;
    }

    private static void Seed(VerifiedCache cache, string[] roots, IEnumerable<RuntimeFile> list, CancellationToken ct)
    {
        if (roots.Length == 0) return;
        var needed = list.Where(f => f.Size > 0 && !File.Exists(cache.Location(f.Sha256)))
            .DistinctBy(f => f.Sha256).ToDictionary(f => f.Sha256);
        var sizes = needed.Values.Select(f=>f.Size).ToHashSet();
        foreach (var root in roots)
        {
            if (!Directory.Exists(root) || new Uri(Path.GetFullPath(root)).IsUnc ||
                File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)) continue;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint, MaxRecursionDepth = 28 };
            foreach (var f in new DirectoryInfo(root).EnumerateFiles("*",options))
            {
                ct.ThrowIfCancellationRequested();
                if (needed.Count == 0) return;
                // Some installers rename the very same asset index (e.g. 1.19.json
                // versus 1.19.2-1.19.json). Only the byte count and digest are authoritative.
                if (!sizes.Contains(f.Length) || f.Name.Equals("eula.json",StringComparison.OrdinalIgnoreCase) ||
                    f.Name.Equals("eula.txt",StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var sha = CompatPlan.Digest(f.FullName);
                    if (!needed.ContainsKey(sha)) continue;
                    if (cache.TryLinkVerifiedObject(f.FullName, sha, f.Length))
                    {
                        needed.Remove(sha);
                        continue;
                    }
                    var dest = cache.Location(sha);
                    File.Copy(f.FullName,cache.Location(sha+".seed"),true);
                    if (CompatPlan.Digest(dest+".seed")==sha)
                    {
                        File.Move(dest+".seed",dest,true);
                        needed.Remove(sha);
                    }
                    else File.Delete(dest+".seed");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    // A resident agent can otherwise keep the committed audit/staging heap
    // while idle. Return it at phase boundaries, before sampling physical RAM.
    internal static void ReleaseTemporaryMemory()
    {
        const long threshold = 32L * 1024 * 1024;
        if (GC.GetGCMemoryInfo().TotalCommittedBytes >= threshold || GC.GetTotalMemory(false) >= threshold)
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    internal async Task<string[]> AuditAsync(RunnerHost host, MatrixPlan plan, CancellationToken ct)
    {
        var cache = new VerifiedCache(Path.Combine(host.DataDir,"objects"), shareRuntime: true);
        // Validate every item against its manifest. Only the first occurrence of
        // each non-empty object is needed for seeding and the ordered missing list.
        var all = new Dictionary<string, RuntimeFile>(StringComparer.Ordinal);
        foreach (var item in plan.Items)
        {
            if (Capability(item)==null) continue;
            var p = Index.Profiles[item.Id];
            var key = p.Files.Sha256;
            await cache.PopulateAsync([new(key,key,p.Files.Size)],source,_=>{},ct);
            foreach (var file in ReadFiles(cache.Location(key), p, item))
            {
                if (file.Size == 0) continue;
                if (!all.TryAdd(file.Sha256, file) && all[file.Sha256].Size != file.Size)
                    throw new InvalidDataException("同一环境资源的锁定大小不一致");
            }
        }
        Seed(cache, host.ResourceRoots, all.Values, ct);
        return all.Keys.Where(sha =>
        {
            ct.ThrowIfCancellationRequested();
            string path = cache.Location(sha);
            return !File.Exists(path) || CompatPlan.Digest(path) != sha;
        }).ToArray();
    }

    internal static string Workspace(string dir, string challenge)
    {
        if (!Guid.TryParseExact(challenge, "N", out _)) throw new InvalidDataException("无效尝试");
        var temp = new VerifiedCache(Path.GetTempPath());
        return temp.Location("cit/" + Protocol.Digest(Path.GetFullPath(dir))[..6] + challenge[..12]);
    }

    internal static async Task CleanAsync(string dir, string challenge)
    {
        // Windows can briefly hold the JVM executable and DLLs after process exit.
        // Revalidate the workspace on each attempt, even after a partial deletion.
        for (int delay = 50; ; delay *= 2)
        {
            var root = Workspace(dir, challenge);
            if (!Directory.Exists(root)) return;
            if (!Path.GetFullPath(root).StartsWith(Path.GetFullPath(Path.Combine(Path.GetTempPath(),"cit")) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("实例目录不安全");
            try
            {
                Directory.Delete(root, true);
                return;
            }
            catch (Exception e) when (OperatingSystem.IsWindows() && delay <= 1600 &&
                (e is UnauthorizedAccessException || e is IOException && e.HResult is
                    unchecked((int)0x80070020) or unchecked((int)0x80070021) or unchecked((int)0x80070091)))
            {
                await Task.Delay(delay);
            }
        }
    }

    internal async Task PrepareAsync(string dir, string root, MatrixItem item, Profile profile, CancellationToken ct, bool pythonOnly = false, string[]? roots = null, ManagedJava? java = null)
    {
        var env = Path.GetFullPath(Path.Combine(root, "env"));
        var destination = new VerifiedCache(env);
        var cache = new VerifiedCache(Path.Combine(dir, "objects"), shareRuntime: true);
        await sync.WaitAsync(ct);
        try
        {
            var key = profile.Files.Sha256;
            await cache.PopulateAsync([new(key, key, profile.Files.Size)], source, _ => { }, ct);
            var list = ReadFiles(cache.Location(key), profile, item);
            if (pythonOnly) list = list.Where(f => f.Path.StartsWith("py/", StringComparison.Ordinal) ||
                f.Path=="client.json" && (ManagedCatalog.SupportsFabric(item) || ManagedCatalog.SupportsSolo(item) || ManagedCatalog.SupportsExtra(item)) ||
                f.Path is "client.json" or "network.json" && ManagedCatalog.SupportsNetwork(item)).ToArray();
            // ReadFiles already validated the relative names. Resolve and check every
            // component against the filesystem at copy time, not during length arithmetic.
            var longest = list.Max(f => Math.Max(env.Length + 1 + f.Path.Length,
                f.Path.StartsWith("server/") ? Path.Combine(root, "s", new string('0', 24), f.Path).Length : 0));
            if (longest >= 250) throw new PathTooLongException($"Windows 实例最长路径 {longest}");
            if (new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace < list.Sum(f => f.Size) + 1073741824)
                throw new IOException("实例磁盘空间不足");
            var objects = list.Where(f => f.Size > 0).DistinctBy(f => f.Sha256)
                .Select(f => f with { Path = f.Sha256 }).ToArray();
            if (roots != null) Seed(cache,roots,list,ct);
            var missing = await cache.PopulateAndCountMissingAsync(objects, source, _ => { }, ct, environmentObject: true);
            int count = list.Length;
            if (java != null && !pythonOnly)
            {
                list = await java.StageAsync(list, cache, ManagedJava.LocalRoot(), env, ct);
                longest = Math.Max(longest,java.Longest);
            }
            await Parallel.ForEachAsync(list, RuntimeFileIO.CreateParallelOptions(ct),
                (f, token) =>
                {
                    var to = destination.Location(f.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    if (f.Size == 0) File.Create(to).Dispose();
                    else File.Copy(cache.Location(f.Sha256), to);
                    if (RuntimeFileIO.Hash(to, token) != f.Sha256) throw new InvalidDataException("实例副本校验失败 " + f.Path);
                    return ValueTask.CompletedTask;
                });
            File.WriteAllText(Path.Combine(root, "files.json"), Protocol.Encode(new { key, longest, missing, count }));
        }
        finally { sync.Release(); }
    }

    // The controller/agent owns an exclusive data-directory lock. A marker from a
    // previous process is safe to recover before admitting any work. Preserve all
    // forensic files except the two temporary permissions created by this adapter.
    internal static void RecoverPermissions(string dir)
    {
        string path = new VerifiedCache(dir).Location("managed-active");
        if (!Directory.Exists(path)) return;
        foreach (string file in Directory.EnumerateFiles(path))
        {
            var id = Path.GetFileName(file);
            if (!Guid.TryParseExact(id,"N",out _)) continue;
            RevokeTemporary(dir,id);
            File.Delete(file);
        }
    }

    internal static void RevokeTemporary(string dir, string challenge)
    {
        var root = Workspace(dir,challenge);
        if (!Directory.Exists(root)) return;
        var tree = new VerifiedCache(root);
        var local = tree.Location("local-permission");
        if (File.Exists(local) && File.ReadAllText(local) == challenge) File.Delete(local);
        foreach (var group in new[] {"instances","s"})
        {
            var parent = tree.Location(group);
            if (!Directory.Exists(parent)) continue;
            foreach (var child in Directory.EnumerateDirectories(parent))
            {
                var id = Path.GetFileName(child);
                if (!Regex.IsMatch(id,@"\A[0-9]{8}-[0-9]{6}-[0-9a-f]{8}\z")) continue;
                string path = tree.Location($"{group}/{id}/server/eula.txt");
                if (!File.Exists(path) || new FileInfo(path).Length > 512) continue;
                var value = File.ReadAllText(path).ReplaceLineEndings("\n");
                if (value is "# Temporary, from local ChatImage Test Runner authorization\neula=true\n" or
                    "# Temporary local server authorization\neula=true\n") File.Delete(path);
            }
        }
    }

    internal async Task<byte[]> RunAsync(RunnerHost host, MatrixItem item, MatrixLease lease, CancellationToken ct, bool? probeOnly = null)
    {
        if (previousReplay) throw new InvalidOperationException("旧适配器只允许离线重放");
        var marker = new VerifiedCache(host.DataDir).Location("managed-active/" + lease.Challenge);
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        using (var stream = File.Open(marker,FileMode.CreateNew,FileAccess.Write,FileShare.Read)) stream.Flush(true);
        try { return await RunAttemptAsync(host,item,lease,ct,probeOnly); }
        finally
        {
            RevokeTemporary(host.DataDir,lease.Challenge);
            File.Delete(marker);
        }
    }

    private async Task<byte[]> RunAttemptAsync(RunnerHost host, MatrixItem item, MatrixLease lease, CancellationToken ct, bool? probeOnly)
    {
        var p = Index.Profiles[item.Id];
        var root = Workspace(host.DataDir, lease.Challenge);
        if (Directory.Exists(root)) throw new InvalidDataException("尝试目录已存在");
        Directory.CreateDirectory(root);
        using var java = new ManagedJava();
        await PrepareAsync(host.DataDir, root, item, p, ct, roots:host.ResourceRoots, java:java);
        if (lease.Node != "local" && probeOnly == null) ReleaseTemporaryMemory();
        bool Allowed() => MatrixRuntime.Authorized(host, item);
        if (!Allowed()) throw new UnauthorizedAccessException("本机授权已撤销");
        if (item.Layer == "L3" && lease.Runtime.BuiltIn)
        {
            var env = Path.Combine(root, "env");
            var spec = lease.Runtime.Reconstruct(item, Index.Release);
            var probe = spec with {
                JavaHome = java.Homes["j" + p.Java], Installation = Path.Combine(env, "server"),
                ModJar = Path.Combine(env, "mods", item.Jars[0]),
                PluginJar = spec.PluginHash == null ? null : Path.Combine(env, "mods", item.Jars[1]),
                Addon = spec.Addon == null ? null : spec.Addon with { Jar = Path.Combine(env, "addon", p.AddonFile!) }
            };
            if (probe.InspectInstallation(ct) != p.Installation) throw new InvalidDataException($"{item.Id} 专服安装摘要不同");
            File.WriteAllText(Path.Combine(root, "prepared.json"), p.Installation);
            if (probeOnly == false) return [];
            var result = item.Case == "K14"
                ? await probe.RunControlsAsync(root, Allowed, ct, p.Installation!, lease.Challenge,
                    dedicatedWorkspace:true, jarDataDir:host.DataDir)
                : await probe.RunAsync(root, Allowed, ct, expectedInstallation: p.Installation,
                    challenge: lease.Challenge, jarDataDir:host.DataDir);
            return await File.ReadAllBytesAsync(result, ct);
        }
        return await MatrixDrivers.RunManagedAsync(root, item, lease, ct, probeOnly, java.Homes);
    }
}

public sealed partial class MatrixDrivers
{
    internal static async Task ReplayManagedAsync(string root, string archive, CancellationToken ct, MatrixItem? item=null)
    {
        bool fabric = item != null && (ManagedCatalog.SupportsFabric(item) || ManagedCatalog.SupportsSolo(item) || ManagedCatalog.SupportsExtra(item));
        bool network = item != null && ManagedCatalog.SupportsNetwork(item);
        var code = Directory.CreateDirectory(Path.Combine(root,"driver")).FullName;
        bool roster = ManagedEnvironment.NeedsRoster(item);
        foreach (var (name, bytes) in roster ? ManagedEnvironment.Adapter :
                 fabric || network ? ManagedEnvironment.BaseAdapter : ManagedEnvironment.LegacyAdapter)
            await File.WriteAllBytesAsync(Path.Combine(code,name),bytes,ct);
        var exe = Path.Combine(root,"env","py","python.exe");
        if (fabric || network || roster) await File.WriteAllTextAsync(Path.Combine(root,"item.json"),Protocol.Encode(item),ct);
        var script = Path.Combine(code,roster ? "roster_driver.py" :
            item!=null && ManagedCatalog.SupportsChatPlugin(item) ? "plugin_chat.py" :
            item!=null && ManagedCatalog.History(item) ? "history_control.py" :
            item!=null && ManagedCatalog.Menu(item) ? "mod_menu.py" :
            item!=null && ManagedCatalog.Renderer(item) ? "renderer.py" :
            item != null && ManagedCatalog.SupportsExtra(item) ? "solo_extras.py" :
            network ? "mod_network.py" : fabric ? "fabric_client.py" : "replay.py");
        var driver = new Registration([],new(exe,CompatPlan.Digest(exe)),[],new(script,CompatPlan.Digest(script)),300);
        try { await ExecuteAsync(driver,root,archive,ct); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            throw new InvalidDataException("主节点原始证据重放失败 " + MatrixArchive.Diagnosis(root,e),e);
        }
    }

    internal static async Task<byte[]> RunManagedAsync(string root, MatrixItem item, MatrixLease lease, CancellationToken ct, bool? probeOnly,
        IReadOnlyDictionary<string,string> javaHomes)
    {
        var code = Directory.CreateDirectory(Path.Combine(root, "driver")).FullName;
        bool fabric = ManagedCatalog.SupportsFabric(item) || ManagedCatalog.SupportsSolo(item) || ManagedCatalog.SupportsExtra(item);
        bool network = ManagedCatalog.SupportsNetwork(item);
        bool roster = ManagedEnvironment.NeedsRoster(item);
        foreach (var (name, bytes) in roster ? ManagedEnvironment.Adapter :
                 fabric || network ? ManagedEnvironment.BaseAdapter : ManagedEnvironment.LegacyAdapter)
            await File.WriteAllBytesAsync(Path.Combine(code, name), bytes, ct);
        var exe = Path.Combine(root, "env", "py", "python.exe");
        var script = Path.Combine(code, roster ? "roster_driver.py" :
            ManagedCatalog.SupportsChatPlugin(item) ? "plugin_chat.py" :
            ManagedCatalog.History(item) ? "history_control.py" :
            ManagedCatalog.Menu(item) ? "mod_menu.py" :
            ManagedCatalog.Renderer(item) ? "renderer.py" :
            ManagedCatalog.SupportsExtra(item) ? "solo_extras.py" :
            network ? "mod_network.py" : fabric ? "fabric_client.py" : "driver.py");
        var driver = new Registration([item.Id], new(exe, CompatPlan.Digest(exe)), [], new(script, CompatPlan.Digest(script)),
            item.Case=="K17" ? 3600 : 1800);
        var binding = Bind(item, lease.Challenge, lease.Runtime.Fingerprint);
        var request = Path.Combine(root, "request.json");
        await File.WriteAllTextAsync(request, Runner.Core.Protocol.Encode(new { binding, item, probe = probeOnly }), ct);
        var permission = Path.Combine(root, "local-permission");
        File.WriteAllText(permission, lease.Challenge);
        try
        {
            await ExecuteAsync(driver, root, request, ct, javaHomes);
            if (probeOnly != null)
            {
                Require(File.Exists(Path.Combine(root,"prepared.json")) &&
                    (probeOnly == false || File.Exists(Path.Combine(root,"launch.json"))), "驱动未完成启动验证");
                return [];
            }
            var receipt = LocalEvidence(root, "receipt.json");
            Require(receipt.Length is > 0 and <= ReceiptLimit, "收据大小无效");
            var bytes = await File.ReadAllBytesAsync(receipt.FullName, ct);
            var result = Parse(bytes);
            Verify(result, item, binding, result.Status);
            CheckFiles(root, result, ct);
            return bytes;
        }
        finally
        {
            File.Delete(permission);
        }
    }
}
