using System.Text.Json;
using Runner.Core;

namespace Runner.Services.Compatibility;

public sealed record NativeGap(string Id, string Reason);
public sealed record NativeSelection(string Stage, int Total, int Selected, string? Output,
    Dictionary<string, int> Layers, NativeGap[] Deferred);

// Resolve the caller's exact V2 item list. Never expand a whole CSV row into add-on tests.
public static class NativePlan
{
    internal static MatrixPlan AddClientVariants(MatrixPlan plan, string[] requested)
    {
        var wanted = requested.Where(id => id.Contains(".single-minimal.", StringComparison.Ordinal) ||
                ManagedCatalog.ExplicitExtraCases.Any(s => id.Contains($".{s}.",StringComparison.Ordinal)))
            .ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0) return plan;
        List<MatrixItem> items = [];
        foreach (var item in plan.Items)
        {
            if (item is { Kind: "native", Case: "single", ClientLoader: "Fabric", Deployment: "client" } &&
                item.Client == item.PlanId)
            {
                string id = $"{item.PlanId}.single-minimal.{item.PlanId}";
                if (wanted.Remove(id)) items.Add(item with { Id = id, Case = "single-minimal" });
            }
            if (item is { Case: "single", Kind: "native", Deployment: "client" } && item.Client == item.PlanId)
                foreach (var scenario in ManagedCatalog.ExplicitExtraCases)
                    if (wanted.Remove($"{item.PlanId}.{scenario}.{item.PlanId}"))
                        items.Add(ManagedCatalog.ExtraItem(item,scenario));
            items.Add(item);
        }
        if (wanted.Count != 0) throw new InvalidDataException("最小安装仅适用于原生 Fabric 单人分项");
        return plan with { Items = items.ToArray() };
    }

    private static bool IsNative(MatrixItem item) =>
        NativeRecoveryCases.Accepts(item) || item.Controls is { Length: 0 } && item switch
        {
            { Kind: "native", Case: "single" or "single-minimal", Deployment: "client" } => true,
            { Kind: "native", Case: "server" or "mod-server" or "network" or "network-full", Deployment: "mod" } => true,
            { Kind: "plugin", Case: "server" or "K16", Deployment: "plugin" } => true,
            _ => ManagedCatalog.SupportsExtra(item)
        };

    internal static ManagedPlan Expand(ManagedPlan request, MatrixPlan plan)
    {
        var ids = new List<string>();
        foreach (var item in plan.Items)
        {
            if (item is { Case: "single", ClientLoader: "Fabric" })
                ids.Add($"{item.PlanId}.single-minimal.{item.PlanId}");
            ids.Add(item.Case == "network" ? $"{item.PlanId}.network-full.{item.PlanId}" : item.Id);
        }
        var distinct = ids.Distinct(StringComparer.Ordinal).ToArray();
        if (distinct.Length > 4096) throw new ArgumentException("扩展后的分项数超过 v2 上限");
        return request with { Items = distinct };
    }

    internal static Dictionary<string, string> Gaps(MatrixPlan plan, Dictionary<string, string>? missing)
    {
        if (plan.Items.Any(item => !IsNative(item)))
            throw new InvalidDataException("仅允许原生单装、单人和纯 Bukkit K15/K16，请指定精确分项");
        var deferred = new Dictionary<string, string>();
        foreach (var item in plan.Items)
        {
            if (item.Blocker != null) deferred[item.Id] = item.Blocker;
            else if (missing != null && missing.TryGetValue(item.Id, out var reason)) deferred[item.Id] = reason;
            else if (missing == null && ManagedEnvironment.DriverStatus(item) is var status &&
                     status.StartsWith("NOT_IMPLEMENTED ", StringComparison.Ordinal)) deferred[item.Id] = status;
        }
        var known = plan.Items.Select(i => i.Id).ToHashSet();
        foreach (var item in plan.Items)
            foreach (var id in MatrixRuntime.Prerequisites(item))
                if (!known.Contains(id) || deferred.ContainsKey(id))
                    deferred.TryAdd(item.Id, $"缺少可用的本轮专服前置 {id}");
        return deferred;
    }

    // Before import, select driver candidates. After import, only allow installed capabilities.
    // Neither phase credits gameplay or accepts a pre-existing result.
    public static NativeSelection Prepare(ManagedPlan request, string csv, string manifest,
        string? catalog, bool extend, string? output, CancellationToken ct)
    {
        if (request.ReuseBatch != null)
            throw new ArgumentException("新范围不沿用旧票据，请用 resume 或 plan --from 处理断点");
        var plan = MatrixRuntime.Resolve(request, csv, manifest, ct);
        if (extend)
        {
            request = Expand(request, plan);
            plan = MatrixRuntime.Resolve(request, csv, manifest, ct);
        }
        MatrixRuntime? inventory = null;
        if (catalog != null)
        {
            inventory = MatrixRuntime.Open(request, catalog, ct);
            if (inventory.Plan.PlanHash != plan.PlanHash || inventory.Plan.ManifestHash != plan.ManifestHash)
                throw new InvalidDataException("资源目录和输入清单不同");
        }
        var deferred = Gaps(plan, inventory?.Missing);
        var keep = plan.Items.Where(i => !deferred.ContainsKey(i.Id)).ToArray();
        if (output != null && keep.Length > 0)
        {
            var selection = new ManagedPlan(2, request.Name, keep.Select(i => i.Id).ToArray(),
                Products: MatrixRuntime.ProductPins(keep), CsvSha256: plan.PlanHash);
            var resolved = MatrixRuntime.Resolve(selection, csv, manifest, ct);
            if (!resolved.Items.Select(i => i.Id).SequenceEqual(selection.Items) ||
                resolved.ManifestHash != plan.ManifestHash || resolved.Items.Any(i => i.Blocker != null))
                throw new InvalidDataException("分项、成品或前置关系在生成计划时变化");
            byte[] body = JsonSerializer.SerializeToUtf8Bytes(selection, Protocol.Json);
            if (body.Length > 1048576 || new Uri(Path.GetFullPath(output)).IsUnc)
                throw new InvalidDataException("输出需为不超过 1 MiB 的本机新文件");
            using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write);
            file.Write(body);
        }
        return new(inventory == null ? "CANDIDATES" : "INVENTORY_ONLY", plan.Items.Length, keep.Length,
            keep.Length == 0 ? null : output, keep.GroupBy(i => i.Layer).ToDictionary(g => g.Key, g => g.Count()),
            deferred.Select(entry => new NativeGap(entry.Key, entry.Value)).ToArray());
    }
}
