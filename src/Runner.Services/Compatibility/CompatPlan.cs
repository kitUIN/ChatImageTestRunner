using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;
using Runner.Build;
using Runner.Minecraft;

namespace Runner.Services.Compatibility;

public sealed record CompatItem(string Id, string Kind, string Minecraft, string Server, string Build,
    string Target, string Cases, string Clients, string Scope, string? Blocker, string? InstallationHash,
    [property: JsonIgnore] LocalServerProbe? Probe)
{
    public bool Runnable => Blocker == null;
}

public sealed record CompatPlan(string PlanHash, string ManifestHash, string InventoryHash, CompatItem[] Items)
{
    public int Ready => Items.Count(x => x.Runnable);
    public int Blocked => Items.Length - Ready;

    private sealed record Installation(string Server, string Minecraft, string Build, string Runtime, string JavaHome,
        string? Target = null, string? Addon = null, string? AddonHash = null,
        string? CoreHash = null, string? UpstreamHash = null);

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, PropertyNameCaseInsensitive = false
    };

    internal static string Digest(string path) => RuntimeFileIO.Hash(path);

    public static CompatPlan Load(string csv, string manifest, string inventory, string? ids, CancellationToken ct) =>
        Load(csv, manifest, inventory, ids, ct, singleOnly: false);

    // Only the matrix's separate mod-server control may omit a planned add-on.
    internal static CompatPlan Load(string csv, string manifest, string inventory, string? ids, CancellationToken ct,
        bool singleOnly)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(inventory))!;
        string Local(string path)
        {
            var full = Path.GetFullPath(path, folder);
            if (new Uri(full).IsUnc) throw new InvalidDataException("运行环境必须位于本机");
            return full;
        }
        var planHash = Digest(csv);
        var manifestHash = Digest(manifest);
        var inventoryHash = Digest(inventory);
        var installs = JsonSerializer.Deserialize<Dictionary<string, Installation>>(File.ReadAllText(inventory), Json)
            ?? throw new InvalidDataException("运行环境清单为空");
        var catalog = new ReleaseCatalog(manifest);
        var packages = new Dictionary<string, ReleaseTarget>();
        ReleaseTarget Inspect(string file) => packages.TryGetValue(file, out var item) ? item :
            packages[file] = catalog.InspectJar(file);
        var selected = ids?.Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (selected?.Contains("") == true) throw new ArgumentException("计划编号不能为空");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<CompatItem>();
        using var parser = new TextFieldParser(csv, Encoding.UTF8, true) { Delimiters = [","] };
        var header = parser.ReadFields() ?? throw new InvalidDataException("兼容计划为空");
        if (header.Distinct().Count() != header.Length) throw new InvalidDataException("兼容计划列名重复");
        while (!parser.EndOfData)
        {
            ct.ThrowIfCancellationRequested();
            var fields = parser.ReadFields()!;
            if (fields.Length != header.Length) throw new InvalidDataException($"计划列数错误，行号 {parser.LineNumber}");
            var row = header.Zip(fields).ToDictionary(x => x.First, x => x.Second);
            string id = row["plan_id"], kind = row["kind"], mc = row["runtime_mc"], server = row["server"];
            string build = row["build"], target = row["server_target"];
            if (!Regex.IsMatch(id, @"\A[A-Z][A-Z0-9]{1,31}\z") || !seen.Add(id))
                throw new InvalidDataException($"重复或无效的计划编号 {id}");
            if (selected != null && !selected.Remove(id)) continue;
            if (singleOnly)
            {
                if (kind != "native") throw new InvalidDataException("仅原生服可使用单装预检");
                target = "仅 ChatImage";
            }
            string scope = kind switch
            {
                "native" => target == "仅 ChatImage" ? "单装复启" : "共装复启及模组信号",
                "plugin" => "K15 纯插件频道与复启",
                "hybrid" => "双装复启及插件自停",
                _ => throw new InvalidDataException($"未知环境类型 {kind}")
            };
            string? error = null, fingerprint = null;
            LocalServerProbe? probe = null;
            try
            {
                if (row["screening"] != "候选") throw new InvalidDataException("计划预检受阻，" + row["conditions"]);
                var hybrid = kind == "hybrid" ? HybridCore.Match(server, mc, build, row["platform"], catalog.ReleaseVersion) : null;
                if (kind == "hybrid" && hybrid == null && (server != "Arclight" || !row["platform"].StartsWith("Forge ")))
                    throw new NotSupportedException("混合服尚无此核心和加载器版本的双装驱动");
                if (mc == "1.16.5" && hybrid == null && (kind, server) is not (("native", "Fabric" or "Forge") or ("plugin", "Paper")))
                    throw new NotSupportedException("尚无此 1.16.5 专服组合的驱动");
                if (!installs.TryGetValue(id, out var env) || env == null)
                    throw new InvalidDataException("缺少本机运行环境");
                if (env.Minecraft != mc || env.Server != server || env.Build != build)
                    throw new InvalidDataException("运行环境的核心、MC 或构建号与计划不符");
                var jars = row["server_jar"].Split('|', StringSplitOptions.TrimEntries);
                if (jars.Length != (kind == "hybrid" ? 2 : 1)) throw new InvalidDataException("计划成品数量不符");
                var main = Inspect(jars[0]);
                var plugin = kind == "hybrid" ? Inspect(jars[1]) : null;
                string loader = kind switch { "hybrid" => hybrid?.Loader ?? "forge", "plugin" => "bukkit", _ => server.ToLowerInvariant() };
                if (main.Loader != loader || plugin != null && plugin.Loader != "bukkit")
                    throw new InvalidDataException("成品加载器与计划不符");
                ServerAddon? addon = null;
                if (kind == "native" && target != "仅 ChatImage")
                {
                    if (env.Target != target || env.Addon == null || env.AddonHash == null)
                        throw new InvalidDataException("共装模组或版本不匹配，不能用单装代替");
                    addon = new(target[..target.LastIndexOf(' ')], Local(env.Addon), env.AddonHash);
                }
                else if (!singleOnly && (env.Addon != null || env.AddonHash != null))
                    throw new InvalidDataException("本分支不允许额外模组");
                var core = kind == "plugin" ? new BukkitCore(server, catalog.ReleaseVersion,
                    env.CoreHash ?? "", env.UpstreamHash ?? "") : null;
                probe = new(loader, mc, kind == "hybrid" ? hybrid?.LoaderVersion ?? row["platform"]["Forge ".Length..] : build,
                    Local(env.JavaHome), Local(env.Runtime), main.Path, main.Sha256, kind == "hybrid" && server == "Arclight",
                    plugin?.Path, plugin?.Sha256, addon, core, hybrid);
                fingerprint = probe.InspectInstallation(ct);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or InvalidOperationException or
                NotSupportedException or ArgumentException or UnauthorizedAccessException or KeyNotFoundException or FormatException)
            {
                probe = null;
                error = e.Message;
            }
            items.Add(new(id, kind, mc, server, build, target, singleOnly ? "S01|S02" : row["cases"],
                row["client_refs"], scope, error, fingerprint, probe));
        }
        if (selected?.Count > 0) throw new ArgumentException("计划中没有 " + string.Join(", ", selected));
        if (items.Count == 0) throw new InvalidDataException("没有选中兼容计划条目");
        if (planHash != Digest(csv) || manifestHash != Digest(manifest) || inventoryHash != Digest(inventory))
            throw new InvalidDataException("预检期间输入已变化，请重新运行");
        return new(planHash, manifestHash, inventoryHash, items.ToArray());
    }
}
