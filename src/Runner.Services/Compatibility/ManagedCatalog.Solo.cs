using System.Text.Json;
using Runner.Core;
using Runner.Minecraft;

namespace Runner.Services.Compatibility;

public static partial class ManagedCatalog
{
    // These branches have an exact, separately compiled integrated-world observer.
    // Merely possessing an L4 network client never qualifies a single-player job.
    private static readonly Dictionary<string, (string Loader, string Mc, string Build, int Java)> SoloTargets = new()
    {
        ["V31"] = ("Forge", "1.16.5", "36.2.34", 8),
        ["V33"] = ("Forge", "1.18.1", "39.1.0", 17),
        ["V34"] = ("Forge", "1.18.2", "40.3.0", 17),
        ["V35"] = ("Forge", "1.19", "41.1.0", 17),
        ["V37"] = ("Forge", "1.19.2", "43.5.0", 17),
        ["V38"] = ("Forge", "1.19.3", "44.1.0", 17),
        ["V39"] = ("Forge", "1.19.4", "45.4.0", 17),
        ["V41"] = ("Forge", "1.20.1", "47.4.32", 17),
        ["V42"] = ("Forge", "1.20.2", "48.1.0", 17),
        ["V44"] = ("NeoForge", "1.20.2", "20.2.93", 17),
        ["V46"] = ("NeoForge", "1.20.4", "20.4.253", 17),
        ["V48"] = ("NeoForge", "1.20.6", "20.6.144", 21),
        ["V49"] = ("NeoForge", "1.21", "21.0.167", 21),
        ["V50"] = ("NeoForge", "1.21.1", "21.1.269", 21),
        ["V52"] = ("NeoForge", "1.21.3", "21.3.100", 21),
        ["V53"] = ("NeoForge", "1.21.4", "21.4.161", 21),
        ["V54"] = ("NeoForge", "1.21.5", "21.5.101", 21),
        ["V56"] = ("NeoForge", "26.1.2", "26.1.2.130", 25),
        ["V57"] = ("NeoForge", "26.2", "26.2.0.95", 25),
        ["V58"] = ("NeoForge", "26.3", "26.3.0.119", 25),
    };

    internal static bool SupportsSolo(MatrixItem item) =>
        item is { Kind: "native", Layer: "L2", Case: "single", Deployment: "client",
            Checks: ["boot", "world", "chat", "media", "gif"], Controls.Length: 0 } &&
        // BuildNativeSolo pins the 2.0.1 products. Never advertise this observer for a historical release.
        item.Jars is [var product] && product.StartsWith("ChatImage-2.0.1+", StringComparison.Ordinal) &&
        SoloTargets.TryGetValue(item.PlanId, out var target) &&
        item.PlanId == item.Client && item.Id == $"{item.PlanId}.single.{item.PlanId}" &&
        item.Server == target.Loader && item.ClientLoader == target.Loader && item.Minecraft == target.Mc &&
        item.Build == target.Build && item.ClientBuild == target.Build;

    internal static void ValidateSolo(MatrixItem item, int java, Dictionary<string,string> names)
    {
        if (!SupportsSolo(item) || java != SoloTargets[item.PlanId].Java ||
            !names.ContainsKey("py/python.exe") || !names.ContainsKey("client.json") ||
            !names.ContainsKey("observer.jar") || !names.ContainsKey($"j{java}/bin/java.exe") ||
            !names.Keys.Any(n => n.StartsWith("game/libraries/", StringComparison.Ordinal)) ||
            !names.Keys.Any(n => n.StartsWith("assets/indexes/", StringComparison.Ordinal)) ||
            names.Keys.Any(n => !(n is "client.json" or "observer.jar" || n == "mods/"+item.Jars.Single() ||
                n.Split('/')[0] is "game" or "assets" or "py" || n.StartsWith($"j{java}/", StringComparison.Ordinal))))
            throw new InvalidDataException("原生单人客户端、JDK 或观察器资源不匹配");
    }

    private sealed partial class NetworkInventory
    {
        internal Profile ExportSolo(MatrixItem item, string products)
        {
            if (!bundle.Profiles.TryGetValue(item.Id, out var client))
                throw new InvalidDataException(bundle.Missing.GetValueOrDefault(item.Id) ?? "缺少原生单人观察器与客户端锁");
            if (!SupportsSolo(item) || client.Minecraft != item.Minecraft || client.Loader != item.ClientLoader ||
                client.Build != item.ClientBuild || client.ClientId != item.Client ||
                client.Java != SoloTargets[item.PlanId].Java)
                throw new InvalidDataException("单人客户端版本或 Java 与计划不符");
            var files = ReadClient(client).ToList();
            string name = item.Jars.Single();
            var release = store.Add(Path.Combine(products, name), item.JarHashes.Single());
            files.Add(new("mods/"+name, release.Sha256, release.Size));
            var names = files.ToDictionary(f => f.Path, f => f.Sha256, StringComparer.OrdinalIgnoreCase);
            ValidateSolo(item, client.Java, names);
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(objects, names["client.json"])),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            var cfg = doc.RootElement;
            if (cfg.GetProperty("observer").GetString() != names["observer.jar"] ||
                cfg.GetProperty("product").GetString() != release.Sha256 ||
                cfg.GetProperty("loader").GetString() != client.Loader || cfg.GetProperty("mc").GetString() != client.Minecraft ||
                cfg.GetProperty("build").GetString() != client.Build || cfg.GetProperty("client").GetString() != item.Client ||
                cfg.GetProperty("java").GetInt32() != client.Java ||
                cfg.GetProperty("api").ValueKind != JsonValueKind.Null || cfg.GetProperty("addons").EnumerateObject().Any())
                throw new InvalidDataException("单人观察器、成品或安装配置漂移");
            return new(store.Index(files), client.Java, Driver: "native-solo-v1");
        }
    }
}
