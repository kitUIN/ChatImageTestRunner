using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Runner.Minecraft;

namespace Runner.Services.Compatibility;

internal static class NativeRecoveryCases
{
    private static readonly string[] Cases = ["R02","R03","R04","R05","R06","R07"];

    internal static bool Accepts(MatrixItem item) =>
        item is { Kind:"native", Layer:"L4", Deployment:"mod", ClientLoader:"Fabric" or "Forge" or "NeoForge",
            Controls.Length:0, Checks.Length:1, Jars.Length:1, JarHashes.Length:1 } &&
        item.Client == item.PlanId && item.ClientLoader == item.Server && item.ClientBuild == item.Build &&
        item.Checks[0] == item.Case && Cases.Contains(item.Case) &&
        item.Id == $"{item.PlanId}.{item.Case}.{item.PlanId}" && Regex.IsMatch(item.PlanId, @"\AV\d\d\z");

    internal static MatrixPlan Expand(MatrixPlan plan, string[] requested)
    {
        var wanted = requested.Where(id => Regex.IsMatch(id, @"\.R0[2-7]\.")).ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0) return plan;
        List<MatrixItem> items = [];
        foreach (var item in plan.Items)
        {
            items.Add(item);
            if (item.Case != "network") continue;
            foreach (var check in Cases)
            {
                string id = $"{item.PlanId}.{check}.{item.PlanId}";
                if (!wanted.Remove(id)) continue;
                var session = item with { Id=id, Case=check, Checks=[check] };
                if (!Accepts(session))
                    throw new InvalidDataException("原生故障会话只允许同版同加载器的单装分项");
                items.Add(session);
            }
        }
        if (wanted.Count > 0) throw new ArgumentException("原生故障会话编号不符 " + string.Join(", ",wanted));
        return plan with { Items=items.ToArray() };
    }

    internal static void CheckObserver(MatrixItem item, List<RuntimeFile> files, string objects)
    {
        var indexed = files.ToDictionary(f => f.Path,StringComparer.Ordinal);
        string PathOf(string key) => Path.Combine(objects,indexed[key].Sha256);
        if (new FileInfo(PathOf("client.json")).Length > 1048576)
            throw new InvalidDataException("故障环境锁过大");
        using var config = JsonDocument.Parse(File.ReadAllBytes(PathOf("client.json")));
        if (!config.RootElement.TryGetProperty("recovery",out var recovery) ||
            recovery.GetProperty("version").GetInt32()!=1 ||
            recovery.GetProperty("observer").GetString()!=indexed["observer.jar"].Sha256 ||
            item.Case=="R06" && recovery.GetProperty("expiry").GetString()!=indexed["expiry.jar"].Sha256)
            throw new InvalidDataException("缺少原生故障观察器或过期检查器摘要不符");
        using var observer=ZipFile.OpenRead(PathOf("observer.jar"));
        if (observer.GetEntry("chatimage/tests/Recovery.class") == null)
            throw new InvalidDataException("缺少原生故障观察器");
    }
}
