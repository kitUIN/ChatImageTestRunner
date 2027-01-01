using System.Text;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;
using Runner.Build;

namespace Runner.Services.Compatibility;

/// <summary>A complete, indivisible session. Every control runs on the same worker.</summary>
public sealed record MatrixItem(string Id, string PlanId, string Kind, string Minecraft, string Server,
    string Build, string Case, string? Client, string? Blocker, string[] JarHashes, string Layer, string Deployment,
    string Platform, string? ClientLoader, string? ClientBuild, string ServerTarget, string ClientTarget,
    string[] Checks, string[] Controls, string[] Jars, string Conditions);

public sealed record MatrixPlan(string PlanHash, string ManifestHash, MatrixItem[] Items)
{
    // Keep the K case itself in the receipt contract. A base check alone (for example N01)
    // never demonstrates that a particular add-on feature actually worked.
    private static readonly Dictionary<string, (string Layer, string[] Base)> Cases = new()
    {
        ["K01"] = ("L2", ["boot", "world", "chat"]),
        ["K02"] = ("L4", ["N01", "N02", "N03", "N04"]),
        ["K03"] = ("L4", ["N01", "N02", "N03", "N04", "N05", "R01"]),
        ["K04"] = ("L4", ["N01", "N02", "N03", "N04"]),
        ["K05"] = ("L2", ["settings"]),
        ["K06"] = ("L2", ["parse", "confirm"]),
        ["K08"] = ("L2", ["chat", "history", "layout"]),
        ["K09"] = ("L2", ["paste-text", "drop", "draft", "layout"]),
        ["K10"] = ("L2", ["media", "gif", "history"]),
        ["K11"] = ("L2", ["media", "gif", "layout"]),
        ["K12"] = ("L4", ["N01", "N02", "N03", "N04", "N05"]),
        ["K13"] = ("L4", ["R04"]),
        ["K14"] = ("L3", ["S01", "S02"]),
        ["K15"] = ("L3", ["S01", "S02"]),
        ["K16"] = ("L4", ["N01", "N02", "N03", "N04", "N05", "R01"]),
        ["K17"] = ("L4", ["N01", "N02", "N03", "N04"]),
        ["K18"] = ("L4", ["S01", "N01", "N02", "N03", "N04"])
    };

    private sealed record Row(string Id, string Kind, string Mc, string Server, string Build, string Platform,
        string[] References, string? Blocker, string ClientTarget, string ServerTarget, string[] Cases, string[] Jars,
        string Conditions)
    {
        public string Loader => Platform.Split(' ')[0];
    }

    private sealed record Package(ReleaseTarget? Target, string? Error);

    // Only v2 selections can opt in. Leave the CSV expansion, legacy fingerprints and
    // hybrid contracts unchanged. The extension inherits the exact mod-only installation.
    internal static MatrixPlan WithNativeExtensions(MatrixPlan plan, string[] requested)
    {
        plan = NativeRecoveryCases.Expand(plan, requested);
        var wanted = requested.Where(id => id.Contains(".network-full.", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0) return plan;
        List<MatrixItem> expanded = [];
        foreach (var item in plan.Items)
        {
            expanded.Add(item);
            if (item is not { Kind: "native", Case: "network", Layer: "L4", Deployment: "mod" } ||
                item.Client != item.PlanId) continue;
            string id = $"{item.PlanId}.network-full.{item.PlanId}";
            if (wanted.Remove(id))
                expanded.Add(item with
                {
                    Id = id, Case = "network-full",
                    Checks = [.. item.Checks, "N06", "R01"]
                });
        }
        if (wanted.Count > 0)
            throw new ArgumentException("扩展联机只适用于同版本原生分项 " + string.Join(", ", wanted));
        return plan with { Items = expanded.ToArray() };
    }

    public static MatrixPlan Load(string csv, string manifest, string? ids, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var planHash = CompatPlan.Digest(csv);
        var manifestHash = CompatPlan.Digest(manifest);
        var catalog = new ReleaseCatalog(manifest);
        var rows = ReadRows(csv, ct);
        var selected = ids?.Split(',', StringSplitOptions.TrimEntries);
        var filter = selected?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (filter != null && (filter.Contains("") || filter.Count != selected!.Length))
            throw new ArgumentException("计划编号为空或重复");
        var items = new List<MatrixItem>();
        var packages = new Dictionary<string, Package>();
        foreach (var row in rows.Values)
        {
            ct.ThrowIfCancellationRequested();
            bool whole = filter == null || filter.Remove(row.Id);
            if (!whole && !filter!.Any(id => id.StartsWith(row.Id + ".", StringComparison.OrdinalIgnoreCase))) continue;
            var expanded = new List<MatrixItem>();
            Expand(row, rows, expanded, catalog, packages, ct);
            var selectedItems = expanded.Where(i => filter?.Remove(i.Id) == true || whole).ToList();
            if (!whole && selectedItems.Any(i => i.Layer == "L4"))
                selectedItems.Insert(0, expanded.Single(i => i.Case == "server"));
            items.AddRange(selectedItems);
        }
        if (filter?.Count > 0) throw new ArgumentException("计划中没有 " + string.Join(", ", filter));
        if (items.Count == 0) throw new InvalidDataException("没有选中兼容计划条目");
        if (planHash != CompatPlan.Digest(csv) || manifestHash != CompatPlan.Digest(manifest))
            throw new InvalidDataException("预检期间输入已变化，请重新运行");
        return new(planHash, manifestHash, items.ToArray());
    }

    private static Dictionary<string, Row> ReadRows(string csv, CancellationToken ct)
    {
        using var parser = new TextFieldParser(csv, new UTF8Encoding(false, true), true) { Delimiters = [","] };
        var header = parser.ReadFields() ?? throw new InvalidDataException("兼容计划为空");
        if (header.Distinct().Count() != header.Length || header.Contains(""))
            throw new InvalidDataException("兼容计划列名为空或重复");
        string[] required = ["plan_id", "kind", "runtime_mc", "server", "build", "platform", "client_refs",
            "screening", "client_target", "server_target", "cases", "server_jar", "conditions"];
        if (required.Except(header).FirstOrDefault() is { } missing)
            throw new InvalidDataException($"兼容计划缺少列 {missing}");
        var rows = new Dictionary<string, Row>();
        while (!parser.EndOfData)
        {
            ct.ThrowIfCancellationRequested();
            var fields = parser.ReadFields()!;
            if (fields.Length != header.Length) throw new InvalidDataException($"计划列数错误，行号 {parser.LineNumber}");
            var value = header.Zip(fields).ToDictionary(p => p.First, p => p.Second);
            string id = value["plan_id"];
            if (!Regex.IsMatch(id, @"\A[A-Z][A-Z0-9]{1,31}\z") || rows.ContainsKey(id))
                throw new InvalidDataException($"重复或无效的计划编号 {id}");
            foreach (string key in required)
                if (key != "conditions" && string.IsNullOrWhiteSpace(value[key]))
                    throw new InvalidDataException($"{id} 缺少 {key}");
            string[] List(string key)
            {
                string[] parts = value[key].Split('|', StringSplitOptions.TrimEntries);
                if (parts.Contains("") || parts.Distinct().Count() != parts.Length)
                    throw new InvalidDataException($"{id} 的 {key} 有空值或重复值");
                return parts;
            }
            string? blocker = value["screening"] switch
            {
                "候选" => null,
                "阻塞" => $"{id} 预检受阻，{value["conditions"]}",
                _ => throw new InvalidDataException($"{id} 预检状态无效")
            };
            rows.Add(id, new(id, value["kind"], value["runtime_mc"], value["server"], value["build"],
                value["platform"], List("client_refs"), blocker, value["client_target"], value["server_target"],
                List("cases"), List("server_jar"), value["conditions"]));
        }

        // Resolve references against the complete file, even for --ids selecting only one plugin core.
        foreach (var row in rows.Values)
        {
            if (row.Kind is not ("native" or "plugin" or "hybrid") ||
                !Regex.IsMatch(row.Mc, @"\A[0-9]+\.[0-9]+(?:\.[0-9]+)?\z") || !Version.TryParse(row.Mc, out _))
                throw new InvalidDataException($"{row.Id} 环境类型或运行版本无效");
            if (row.Jars.Length != (row.Kind == "hybrid" ? 2 : 1) ||
                row.Jars.Any(file => !Regex.IsMatch(file, @"\A[a-zA-Z0-9_.+-]+\.jar\z")))
                throw new InvalidDataException($"{row.Id} 计划成品数量或文件名无效");
            foreach (var key in row.References)
                if (!rows.TryGetValue(key, out var client) || client.Kind != "native" || client.Mc != row.Mc)
                    throw new InvalidDataException($"{row.Id} 未引用同 MC 的原生客户端 {key}");
            if (row.Kind == "native" && (row.References is not [var self] || self != row.Id ||
                row.Server != row.Platform || row.Server is not ("Fabric" or "Forge" or "NeoForge")))
                throw new InvalidDataException($"{row.Id} 原生客户端或加载器不符");
            if (row.Kind == "hybrid" && (row.References.Length != 1 || !row.Platform.Contains(' ') ||
                rows[row.References[0]].Server != row.Loader || rows[row.References[0]].Jars[0] != row.Jars[0]))
                throw new InvalidDataException($"{row.Id} 混合服内置加载器或客户端成品不符");
            foreach (var test in row.Cases)
            {
                bool plugin = test is "K13" or "K15" or "K16" or "K17" or "K18";
                if (!Cases.ContainsKey(test) || plugin == (row.Kind == "native") || test == "K18" && row.Kind != "hybrid")
                    throw new InvalidDataException($"{row.Id} 未知或不适用的用例 {test}");
            }
            if (row.Kind != "native" && (!row.Cases.Contains("K15") || !row.Cases.Contains("K16") ||
                row.Kind == "hybrid" && !row.Cases.Contains("K18")))
                throw new InvalidDataException($"{row.Id} 缺少插件或双装仲裁用例");
        }
        return rows;
    }

    private static void Expand(Row row, Dictionary<string, Row> rows, List<MatrixItem> items,
        ReleaseCatalog catalog, Dictionary<string, Package> packages, CancellationToken ct)
    {
        // Pure plugin server checks already prove K15. The existing hybrid dual-install
        // probe alone cannot prove K18, which also needs a mod-only control and transfers.
        string deployment = row.Kind switch
        {
            "plugin" => "plugin",
            "hybrid" => "dual",
            _ => row.ServerTarget == "仅 ChatImage" ? "mod" : "mod-addon"
        };
        Add("server", "L3", deployment, null, row.Kind == "plugin" ? ["K15", "S01", "S02"] : ["S01", "S02"]);
        if (row.Kind == "native") Add("single", "L2", "client", row, ["boot", "world", "chat", "media", "gif"]);
        if (deployment is "dual" or "mod-addon") Add("mod-server", "L3", "mod", null, ["S01", "S02"]);
        if (row.Kind != "plugin") Add("network", "L4", "mod", rows[row.References[0]],
            ["N01", "N02", "N03", "N04", "N05"]);
        foreach (var test in row.Cases)
        {
            if (test == "K15" && row.Kind == "plugin") continue;
            var (layer, checks) = Cases[test];
            string[] controls = test switch
            {
                "K06" or "K13" or "K15" or "K16" => [],
                "K18" => ["mod", "dual"],
                _ => ["G1", "G2", "G3"]
            };
            string mode = test switch
            {
                "K13" => "none",
                "K15" or "K16" or "K17" => "plugin",
                "K18" => "dual",
                "K03" or "K04" or "K14" => "mod-addon",
                _ => layer == "L2" ? "client" : "mod"
            };
            if (layer == "L3") Add(test, layer, mode, null, [test, .. checks], controls);
            else foreach (var key in row.References)
            {
                Add(test, layer, mode, rows[key], [test, .. checks], controls);
                if (row.Kind == "hybrid" && test == "K17")
                    Add(test, layer, "mod", rows[key], [test, .. checks], controls);
            }
        }

        void Add(string test, string layer, string mode, Row? client, string[] checks, string[]? controls = null)
        {
            ct.ThrowIfCancellationRequested();
            string id = test == "server" ? row.Id : $"{row.Id}.{test}";
            if (client != null) id += "." + client.Id;
            if (test == "K17" && row.Kind == "hybrid") id += "." + mode;
            string? error = row.Blocker ?? client?.Blocker;
            var jars = new Dictionary<string, string>();
            if (mode is "mod" or "mod-addon" or "dual") Include(row.Jars[0], row.Loader);
            if (mode is "plugin" or "dual") Include(row.Jars[^1], "Bukkit");
            if (client != null) Include(client.Jars[0], client.Server);
            // On hybrid servers the embedded loader version overrides the native branch build.
            string? build = client != null && row.Kind == "hybrid" ? row.Platform.Split(' ')[1] : client?.Build;
            items.Add(new(id, row.Id, row.Kind, row.Mc, row.Server, row.Build, test, client?.Id, error,
                jars.Values.ToArray(), layer, mode, row.Platform, client?.Server, build, row.ServerTarget,
                row.ClientTarget, checks, controls ?? [], jars.Keys.ToArray(), row.Conditions));

            void Include(string file, string loader)
            {
                if (!packages.TryGetValue(file, out var package))
                {
                    try { package = new(catalog.InspectJar(file), null); }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
                        or KeyNotFoundException or ArgumentException or FormatException or OverflowException or UnauthorizedAccessException)
                    {
                        package = new(null, ex.Message);
                    }
                    packages.Add(file, package);
                }
                jars[file] = package.Target?.Sha256 ?? "";
                error ??= package.Error;
                if (package.Target is not { } target) return;
                // Some builds deliberately cover several patch releases, e.g. Forge 1.18.2 on 1.18.1.
                if (target.Loader != loader.ToLowerInvariant() || loader != "Bukkit" &&
                    Version.Parse(row.Mc).ToString(2) != Version.Parse(target.Minecraft).ToString(2))
                    error ??= $"{file} 与计划加载器或运行版本不符";
            }
        }
    }
}
