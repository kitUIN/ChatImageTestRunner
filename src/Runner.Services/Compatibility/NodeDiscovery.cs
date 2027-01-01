using Runner.Core;
using Runner.Network;

namespace Runner.Services.Compatibility;

// Only sent after the host advertises support in the existing v1 reply's Reason.
// A legacy worker never sees an extra field in a reply.
internal sealed record DiscoverySignal(string Session, string Phase, string Cli, string Adapter,
    bool Publisher, bool AutoUpdate, bool Installed);
public sealed record DiscoveredNode(string Id, string Name, int Connections, bool Connected,
    int CatalogRequests, string Status, string Advice, string? Cli, string? Adapter,
    string? TrustMode, bool? AutoUpdate, bool? Installed, bool? Graphics, bool? Eula,
    bool? AllowServer, bool? AllowNetwork, int? MemoryMb, string[]? Layers, int? Missing,
    int? Unapproved, DateTimeOffset? LastSeen, bool UpgradeObserved, CompatCapacity? Resources,
    Dictionary<string,string>? Unavailable);
public sealed record DiscoveryResult(string Status, string Catalog, string Adapter, string? OfferedUpdate,
    int Paired, int Online, int Ready, int Tcp, int Tls, int AuthenticationFailures, DiscoveredNode[] Nodes);

internal sealed class NodeDiscovery
{
    public const string ProtocolName = "discovery/1";
    private readonly Lock gate = new();
    private readonly MatrixRuntime runtime;
    private readonly ManagedEnvironment pack;
    private readonly EnvironmentOffer offer;
    private readonly Dictionary<string, State> nodes = [];
    private readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string[] expected = [];
    private sealed class State
    {
        public int Requests;
        public string Phase = "AUTHENTICATED";
        public DateTimeOffset? LastSeen;
        public DiscoverySignal? Signal;
        public MatrixPoll? Poll;
        public string[]? Missing;
        public int? Unapproved;
        public int? BeforeUpgrade;
        public bool Upgraded;
        public bool Finished;
    }

    public NodeDiscovery(MatrixRuntime runtime, bool offerUpdate)
    {
        this.runtime = runtime;
        pack = runtime.EnvironmentPack ?? throw new InvalidOperationException("需要托管资源目录");
        if (runtime.Missing.Count > 0) throw new InvalidDataException("缺少计划资源 " + string.Join(",",runtime.Missing.Keys));
        var update = pack.Approval?.Grant.Update;
        if (offerUpdate != (update != null))
            throw new InvalidDataException("只有附带已签名更新的目录才可且必须指定 --offer-update");
        if (update != null)
        {
            var path = pack.InventoryFile(update.Sha256, true);
            if (path == null || update.Size is <= 0 or > 536870912 || new FileInfo(path).Length != update.Size ||
                CompatPlan.Digest(path) != update.Sha256 || CompatPlan.Digest(Environment.ProcessPath!) != update.Sha256)
                throw new InvalidDataException("签名更新与运行中的 CLI 不一致");
            OfflineUpdate.ValidateCli(Environment.ProcessPath!);
        }
        offer = new(Guid.NewGuid().ToString("N"),pack.Identity,runtime.Plan,ManagedEnvironment.AdapterHash,pack.Approval,true);
    }

    public string? Find(string node, string sha, int connections)
    {
        var update = offer.Approval?.Grant.Update;
        if (sha == update?.Sha256)
        {
            lock (gate)
            {
                if (!nodes.TryGetValue(node,out var state) || state.Requests == 0) return null;
                // Older agents don't send progress signals. A signed image request is
                // observable, but it is not proof of a successful replacement.
                state.BeforeUpgrade ??= connections;
                state.Phase = "UPDATING";
            }
        }
        return pack.InventoryFile(sha,update != null);
    }
    public Dictionary<string,string[]> Missing()
    {
        lock (gate) return nodes.Where(n => n.Value.Missing != null).ToDictionary(n => n.Key, n => n.Value.Missing!);
    }

    private void CheckComplete()
    {
        if (expected.Length > 0 && expected.All(id => nodes.GetValueOrDefault(id)?.Finished == true))
            done.TrySetResult();
    }

    public async Task WaitAsync(IEnumerable<string> devices, TimeSpan timeout, CancellationToken ct)
    {
        lock (gate)
        {
            expected = devices.ToArray();
            if (expected.Length == 0) return;
            CheckComplete();
        }
        try { await done.Task.WaitAsync(timeout,ct); }
        catch (TimeoutException) { } // The diagnostic snapshot also covers absent and silent agents.
    }

    private static readonly HashSet<string> Phases = ["HELLO", "CHECKING_FILES", "UPDATING", "UPDATE_FAILED",
        "UPDATE_NOT_AUTHORIZED", "UPDATE_PROFILE_MISSING", "STALE_GENERATION", "SIGNATURE_MISSING",
        "SIGNATURE_REJECTED", "CATALOG_MISMATCH", "ADAPTER_MISMATCH", "AUDIT_FAILED", "COMPLETE"];

    public MatrixReply Exchange(string node, MatrixRequest request, int connections)
    {
        lock (gate)
        {
            if (!nodes.TryGetValue(node, out var state)) nodes[node] = state = new();
            state.LastSeen = DateTimeOffset.UtcNow;
            if (request.Action == "catalog")
            {
                state.Requests++;
                if (state.Signal == null && state.Missing == null && state.BeforeUpgrade == null)
                {
                    state.Phase = state.Requests > 1 ? "LEGACY_NO_DIAGNOSTICS" : "CATALOG_OFFERED";
                    if (state.Requests >= 3 && offer.Approval?.Grant.Update == null)
                    {
                        state.Finished = true;
                        CheckComplete();
                    }
                }
                return new("catalog", Reason:ProtocolName, Environment:offer);
            }
            if (request.Discovery is { } signal)
            {
                if (signal.Session != offer.Batch || !Protocol.IsSha(signal.Cli) || !Protocol.IsSha(signal.Adapter) ||
                    !Phases.Contains(signal.Phase) || state.Requests == 0 ||
                    request.Action != (signal.Phase == "COMPLETE" ? "audit" : "diagnostic")) return new("stop");
                state.Signal = signal;
                state.Phase = signal.Phase;
                if (signal.Phase == "UPDATING") state.BeforeUpgrade ??= connections;
                if (signal.Phase != "COMPLETE")
                {
                    state.Finished = signal.Phase is not ("HELLO" or "CHECKING_FILES" or "UPDATING" or "AUDIT_FAILED" or "UPDATE_FAILED");
                    CheckComplete();
                    return new("ack");
                }
            }
            if (request is not { Action: "audit", Missing: { Length: <= 40000 } missing } ||
                missing.Any(x => !Protocol.IsSha(x)) || state.Requests == 0 ||
                state.Signal != null && request.Discovery == null)
            {
                state.Phase = "PROTOCOL_MISMATCH";
                return new("stop");
            }
            state.Missing = missing.Distinct().ToArray();
            state.Unapproved = state.Missing.Count(sha => !pack.CanSupply(sha));
            state.Poll = request.Poll;
            var update = offer.Approval?.Grant.Update;
            var health = request.Poll?.Health;
            state.Upgraded = ConfirmedUpdate(update,offer.Adapter,state.Signal,state.BeforeUpgrade,connections);
            state.Phase = state.Unapproved != 0 ? "MISSING_RESOURCES" :
                state.Signal == null ? "LEGACY_INVENTORY_ONLY" :
                state.Signal.Adapter != offer.Adapter ? "ADAPTER_MISMATCH" :
                update != null && (state.Signal.Cli != update.Sha256 || state.BeforeUpgrade != null && !state.Upgraded)
                    ? "UPDATE_UNCONFIRMED" :
                health == null || request.Poll!.PlanHash != runtime.Plan.PlanHash ||
                    request.Poll.ManifestHash != runtime.Plan.ManifestHash ? "PROTOCOL_MISMATCH" :
                !health.Eula || !health.AllowServer || runtime.Plan.Items.Any(i => i.Layer == "L4") && !health.AllowNetwork
                    ? "PERMISSION_REQUIRED" :
                !health.Graphics && runtime.Plan.Items.Any(i => i.Layer == "L4") ? "GRAPHICS_REQUIRED" :
                runtime.Capabilities.Any(p => !request.Poll.Layers.Contains(runtime.Items[p.Key].Layer) ||
                    request.Poll.Capabilities.GetValueOrDefault(p.Key) != p.Value) ? "CAPACITY_UNAVAILABLE" : "READY";
            state.Finished = state.Phase != "CAPACITY_UNAVAILABLE";
            CheckComplete();
            return new("ack");
        }
    }

    internal static bool ConfirmedUpdate(Artifact? update, string adapter, DiscoverySignal? signal,
        int? previousConnections, int connections) =>
        update != null && previousConnections is > 0 && connections > previousConnections &&
        signal is { Phase: "COMPLETE", Publisher: true, AutoUpdate: true, Installed: true } &&
        signal.Cli == update.Sha256 && signal.Adapter == adapter;

    private static string Advice(string phase) => phase switch
    {
        "READY" => "已核对资源和接单条件，正式运行仍会验证环境和证据",
        "NO_CONTACT" => "未见此设备认证，请核对常驻 Worker、配对地址和网络。无法判断设备是否开机",
        "DISCONNECTED" => "已断开，检查 Worker 是否重连",
        "AUTHENTICATED" or "PROTOCOL_MISMATCH" => "已认证，未完成托管矩阵握手。核对 agent 模式和协议版本",
        "CATALOG_OFFERED" or "LEGACY_NO_DIAGNOSTICS" => "已提供目录，未收到结果。旧端不会上报目录信任、适配器或升级失败的具体原因",
        "LEGACY_INVENTORY_ONLY" => "旧端已回传盘点，未报告接单能力及升级状态",
        "CATALOG_MISMATCH" => "固定的目录摘要不同，需执行机授权当前目录",
        "ADAPTER_MISMATCH" => "执行机内嵌适配器版本不同，需匹配的已授权升级",
        "SIGNATURE_MISSING" or "SIGNATURE_REJECTED" => "核对执行机固定的发布者、目录签名和适配器绑定",
        "UPDATE_PROFILE_MISSING" or "UPDATE_NOT_AUTHORIZED" => "执行机需明确启用可信发布者自动更新并有相同的已安装登录配置",
        "STALE_GENERATION" => "发布序号未递增，拒绝旧版或同序号换包",
        "UPDATING" or "UPDATE_UNCONFIRMED" => "未确认升级后重新认证和版本匹配",
        "UPDATE_FAILED" => "升级未完成，请检查执行机更新诊断",
        "MISSING_RESOURCES" => "缺少未获分发许可的对象，查看独立缺口清单",
        "PERMISSION_REQUIRED" => "执行机本地服务端、联机或 EULA 授权不完整",
        "GRAPHICS_REQUIRED" => "执行机无可用交互图形会话",
        "CAPACITY_UNAVAILABLE" => "未取得完整接单能力，检查负载、内存、磁盘和图形预算",
        _ => "尚未完成资源盘点，请核对执行机缓存和连接"
    };

    public DiscoveryResult Snapshot(IReadOnlyList<PairedDevice> devices, TransportSnapshot transport)
    {
        lock (gate)
        {
            var rows = devices.Select(device =>
            {
                var state = nodes.GetValueOrDefault(device.Id) ?? new();
                int connections = transport.Authenticated.GetValueOrDefault(device.Id);
                bool online = transport.Connected.Contains(device.Id);
                string status = connections == 0 ? "NO_CONTACT" : !online && state.Phase != "UPDATING"
                    ? "DISCONNECTED" : state.Phase;
                var signal = state.Signal;
                var health = state.Poll?.Health;
                return new DiscoveredNode(device.Id,device.Name,connections,online,state.Requests,status,Advice(status),
                    signal?.Cli,signal?.Adapter,signal == null ? null : signal.Publisher ? "publisher" : "catalog",
                    signal?.AutoUpdate,signal?.Installed,health?.Graphics,health?.Eula,health?.AllowServer,
                    health?.AllowNetwork,health?.MemoryBudget,state.Poll?.Layers,state.Missing?.Length,state.Unapproved,
                    state.LastSeen,state.Upgraded,state.Poll?.Resources,health?.Unavailable);
            }).ToArray();
            int ready = rows.Count(r => r.Status == "READY");
            string status = devices.Count == 0 ? "NO_PAIRED_NODES" : ready != 0 ? "READY" :
                rows.Any(r => r.Connections > 0) ? "BLOCKED" : transport.Rejected > 0 ? "AUTHENTICATION_REJECTED" :
                transport.Tls > 0 ? "NO_AUTHENTICATED_CONTROL" : transport.Tcp > 0 ? "TLS_NOT_ESTABLISHED" : "NO_CONTACT";
            return new(status, pack.Identity.Sha256, offer.Adapter,offer.Approval?.Grant.Update?.Sha256, devices.Count,
                rows.Count(r => r.Connected),ready,transport.Tcp,transport.Tls,transport.Rejected,rows);
        }
    }
}
