namespace Runner.Services.Compatibility;

public static partial class ManagedCatalog
{
    private static readonly string[] ExtraFabricVersions =
    [
        "1.16.5","1.18.2","1.19","1.19.1","1.19.2","1.19.3","1.19.4","1.20","1.20.1","1.20.2",
        "1.20.3","1.20.4","1.20.5","1.20.6","1.21","1.21.1","1.21.2","1.21.3","1.21.4","1.21.5",
        "1.21.6","1.21.7","1.21.8","1.21.9","1.21.10","26.1.2","26.2","26.3","26.4","26.4.1"
    ];

    // Separate leases keep failed or conditional scenarios out of the basic single-player checks.
    internal static readonly string[] ExtraCases = ["single-view","single-input","single-attachment","single-preview","single-settings","single-life"];

    // Request the six checks on their own lease. Never substitute this for the normal view suite.
    internal const string ViewWithoutReload = "single-view-no-reload";
    internal static readonly string[] ExplicitExtraCases = [.. ExtraCases, ViewWithoutReload];

    private static string[] ExtraChecks(string id, string scenario) => scenario switch
    {
        "single-view" when id == "V31" => ["parse","confirm","layout","history","recovery"],
        "single-view" => ["commands","parse","confirm","layout","history","reload","recovery"],
        ViewWithoutReload when id is "V24" or "V25" => ["commands","parse","confirm","layout","history","recovery"],
        "single-input" => ["drop","paste-text","paste-image","draft","multi"],
        "single-attachment" => ["attachment"],
        "single-settings" => ["settings"],
        "single-life" => ["cancel","rejoin"],
        "single-preview" when id is "V03" or "V04" or "V05" or "V35" or "V37" => ["preview"],
        _ => []
    };

    internal static MatrixItem ExtraItem(MatrixItem source, string scenario)
    {
        var extra = source with
        {
            Id = $"{source.PlanId}.{scenario}.{source.PlanId}", Case = scenario,
            Checks = ExtraChecks(source.PlanId, scenario)
        };
        if (source.Case != "single" || !SupportsExtra(extra))
            throw new InvalidDataException("Unrecognized or unsupported extra solo branch");
        return extra;
    }

    internal static bool SupportsExtra(MatrixItem item)
    {
        if (item is not { Kind: "native", Layer: "L2", Deployment: "client",
                Controls.Length: 0, Jars: [var product], JarHashes.Length: 1, Checks.Length: >0 }
            || !product.StartsWith("ChatImage-2.0.1+", StringComparison.Ordinal)
            || item.PlanId != item.Client || item.Id != $"{item.PlanId}.{item.Case}.{item.PlanId}"
            || item.ClientLoader != item.Server || item.ClientBuild != item.Build
            || !item.Checks.SequenceEqual(ExtraChecks(item.PlanId,item.Case))) return false;
        if (item.ClientLoader != "Fabric")
            return SoloTargets.TryGetValue(item.PlanId, out var target) &&
                item.Server == target.Loader && item.Minecraft == target.Mc && item.Build == target.Build;
        int i = Array.IndexOf(ExtraFabricVersions, item.Minecraft);
        return i >= 0 && item.PlanId == $"V{i+1:D2}" && item.Build == "0.20.1";
    }

    internal static void ValidateExtra(MatrixItem item, int java, Dictionary<string,string> names)
    {
        if (!SupportsExtra(item)) throw new InvalidDataException("Unsupported extra solo profile");
        if (item.ClientLoader != "Fabric")
        {
            ValidateSolo(item with { Id=$"{item.PlanId}.single.{item.PlanId}", Case="single",
                Checks=["boot","world","chat","media","gif"] },java,names);
            return;
        }
        int expected = Version.Parse(item.Minecraft).Major >= 26 ? 25 :
            Version.Parse(item.Minecraft) >= new Version(1,20,4) ? 21 : 17;
        if (java != expected || !names.ContainsKey("py/python.exe") || !names.ContainsKey("client.json")
            || !names.ContainsKey("observer.jar") || !names.ContainsKey("game/client.jar")
            || !names.ContainsKey($"j{java}/bin/java.exe")
            || !names.Keys.Any(n => n.StartsWith("assets/indexes/", StringComparison.Ordinal))
            || names.Keys.Any(n => !(n is "client.json" or "observer.jar" || n == "mods/"+item.Jars.Single()
                || n.Split('/')[0] is "game" or "assets" or "py" || n.StartsWith($"j{java}/", StringComparison.Ordinal))))
            throw new InvalidDataException("Invalid minimum-install Fabric solo input");
    }
}
