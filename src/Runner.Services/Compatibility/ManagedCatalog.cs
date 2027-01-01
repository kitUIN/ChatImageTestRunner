using System.Text.Json;
using Runner.Build;
using Runner.Core;
using Runner.Minecraft;

namespace Runner.Services.Compatibility;

public sealed record CatalogReport(string Catalog, string Sha256, int Selected, int Objects,
    string[] Profiles, Dictionary<string,string> Missing);

/// <summary>Local, offline installer. Never executes installation inputs or reads a node's permissions.</summary>
public static partial class ManagedCatalog
{
    private sealed class ContentStore(string root)
    {
        private readonly RuntimeFileStore? shared = RuntimeFileStore.ForDirectory(root);
        private readonly Dictionary<string, Artifact> byPath = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> written = [];
        public int Count => written.Count;

        public Artifact Add(string path, string? expected = null)
        {
            path = Path.GetFullPath(path);
            if (!byPath.TryGetValue(path, out var artifact))
            {
                var file = new FileInfo(path);
                if (new Uri(path).IsUnc || !file.Exists || file.Length > 1073741824 ||
                    file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    file.Name.Equals("eula.txt", StringComparison.OrdinalIgnoreCase) ||
                    file.Name.Equals("eula.json", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("禁止导入链接、授权或无效的运行文件");
                for (var parent = file.Directory; parent != null; parent = parent.Parent)
                    if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        throw new InvalidDataException("禁止从链接目录导入");
                artifact = new(CompatPlan.Digest(path), file.Length);
                byPath.Add(path, artifact);
            }
            if (expected != null && artifact.Sha256 != expected)
                throw new InvalidDataException("安装源在导入时发生变化 " + Path.GetFileName(path));
            if (written.Add(artifact.Sha256))
            {
                string output = Path.Combine(root,artifact.Sha256);
                if (artifact.Size < RuntimeFileStore.MinimumSize || shared?.TryLink(path, output, artifact.Sha256) != true)
                    File.Copy(path, output, false);
                if (new FileInfo(output).Length != artifact.Size || CompatPlan.Digest(output) != artifact.Sha256)
                    throw new InvalidDataException("导入副本与源文件不同");
            }
            return artifact;
        }

        public Artifact Json(object data)
        {
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(data,Protocol.Json);
            string hash = Protocol.Hash(bytes);
            if (written.Add(hash))
            {
                using var stream = File.Open(Path.Combine(root, hash),FileMode.CreateNew,FileAccess.Write);
                stream.Write(bytes);
            }
            return new(hash,bytes.Length);
        }
        public Artifact Index(IEnumerable<RuntimeFile> files) => Json(files.OrderBy(f=>f.Path,StringComparer.Ordinal));
    }

    private static IEnumerable<string> JavaFiles(string home)
    {
        yield return "release";
        foreach (var file in Directory.EnumerateFiles(home))
        {
            var name = Path.GetFileName(file);
            if (new[] {"LICENSE","NOTICE","DISCLAIMER","ASSEMBLY","THIRD"}.Any(p=>name.StartsWith(p,StringComparison.Ordinal)))
                yield return name;
        }
        foreach (var section in new[]{"bin","conf","lib","legal","jre"})
        {
            var folder = Path.Combine(home,section);
            if (!Directory.Exists(folder)) continue;
            foreach (var path in Directory.EnumerateFiles(folder,"*",new EnumerationOptions {
                         RecurseSubdirectories=true,IgnoreInaccessible=false,AttributesToSkip=FileAttributes.ReparsePoint }))
                if (Path.GetFileName(path) != "src.zip")
                    yield return Path.GetRelativePath(home,path).Replace('\\','/');
        }
    }

    public static CatalogReport Export(MatrixInputs inputs, ManagedPlan request, string output, CancellationToken ct,
        string? observer = null, string? clientLock = null, string? runtimeCatalog = null, string? runtimeHash = null,
        string? clientBundle = null, string? bundleHash = null)
    {
        if (inputs.Inventory == null || inputs.Drivers != null || inputs.Project != null)
            throw new ArgumentException("需要本机专服安装清单，不允许外部驱动");
        output = Path.GetFullPath(output);
        if (new Uri(output).IsUnc || Path.Exists(output)) throw new IOException("请指定新的本机输出目录");
        var selected = MatrixRuntime.Resolve(request,inputs.Csv,inputs.Manifest,ct);
        var runtime = new MatrixRuntime(inputs, string.Join(',',selected.Items.Select(i=>i.PlanId).Distinct()),false,ct);
        if (runtime.Plan.PlanHash != selected.PlanHash || runtime.Plan.ManifestHash != selected.ManifestHash)
            throw new InvalidDataException("导入期间输入发生变化");
        var release = new ReleaseCatalog(inputs.Manifest);
        var objects = Directory.CreateDirectory(Path.Combine(output,"objects")).FullName;
        var store = new ContentStore(objects);
        var network = clientBundle != null && Protocol.IsSha(bundleHash) ? new NetworkInventory(store,clientBundle,bundleHash!,ct) :
            clientBundle == null && bundleHash == null ? null : throw new ArgumentException("需要 --network-bundle 和 --network-sha256");
        var clients = clientLock != null && runtimeCatalog != null && Protocol.IsSha(runtimeHash)
            ? new ClientInventory(store,clientLock,runtimeCatalog,runtimeHash!,ct)
            : clientLock == null && runtimeCatalog == null && runtimeHash == null ? null :
                throw new ArgumentException("图形导入需要 --client-lock、--runtime-catalog 和 --runtime-sha256");
        var profiles = new Dictionary<string,Profile>();
        var missing = new Dictionary<string,string>();
        var products = Directory.CreateDirectory(Path.Combine(output,release.ReleaseVersion)).FullName;
        foreach (var (jar, sha) in MatrixRuntime.ProductPins(selected.Items))
        {
            ct.ThrowIfCancellationRequested();
            if (!Protocol.IsSha(sha)) continue; // Keep invalid branches visibly blocked in plan.
            var inspected = release.InspectJar(jar);
            store.Add(inspected.Path,sha);
            File.Copy(Path.Combine(objects,sha),Path.Combine(products,jar),false);
        }
        foreach (var item in selected.Items)
        {
            ct.ThrowIfCancellationRequested();
            if (network!=null && (SupportsNetwork(item) || SupportsSolo(item)) && item.Blocker==null)
            {
                try { profiles.Add(item.Id,SupportsSolo(item) ? network.ExportSolo(item,products) : network.Export(item,products,runtime,observer)); }
                catch (Exception e) when (e is IOException or InvalidDataException or JsonException or KeyNotFoundException
                    or UnauthorizedAccessException or ArgumentException)
                {
                    missing[item.Id] = "NOT_INSTALLED " + item.Id + " " + e.Message;
                }
                continue;
            }
            if (clients != null && SupportsFabric(item) && item.Blocker == null)
            {
                try { profiles.Add(item.Id,clients.Export(item,products)); }
                catch (Exception e) when (e is IOException or InvalidDataException or JsonException or KeyNotFoundException
                    or UnauthorizedAccessException or ArgumentException)
                {
                    missing[item.Id] = "NOT_INSTALLED " + item.Id + " " + e.Message;
                }
                continue;
            }
            var probe = runtime.ServerProbe(item.Id);
            var cap = runtime.Capabilities.GetValueOrDefault(item.Id);
            if (probe == null && observer != null && item is { Case:"K15", Kind:"hybrid", Blocker:null } &&
                runtime.ServerProbe(item.PlanId) is { } dual &&
                HybridCore.Plugin(item.Server,item.Minecraft,item.Build,item.Platform,release.ReleaseVersion) is { } locked)
            {
                probe = (dual with { Hybrid = locked, ObserverSource = observer }).AsHybridPlugin();
                cap = new MatrixCapability(Protocol.Digest(item), probe.InspectInstallation(ct), true);
            }
            if (probe == null || cap == null)
            {
                missing.Add(item.Id, item.Blocker ?? (item.Layer == "L3" ? runtime.Missing.GetValueOrDefault(item.Id) : null)
                    ?? ManagedEnvironment.DriverStatus(item));
                continue;
            }
            var files = new List<RuntimeFile>();
            void Add(string relative, string source, string? hash = null)
            {
                ct.ThrowIfCancellationRequested();
                var entry = store.Add(source,hash);
                files.Add(new(relative,entry.Sha256,entry.Size));
            }
            foreach (var name in probe.RuntimeFiles()) Add("server/"+name,name == "HyObserver.jar" && probe.ObserverSource != null
                ? probe.ObserverSource : Path.Combine(probe.Installation,name));
            foreach (var name in JavaFiles(probe.JavaHome)) Add($"j{probe.JavaMajor}/"+name,Path.Combine(probe.JavaHome,name));
            foreach (var (jar,sha) in item.Jars.Zip(item.JarHashes)) Add("mods/"+jar,Path.Combine(products,jar),sha);
            string? addonName = null;
            if (probe.Addon is { } addon)
            {
                addonName = Path.GetFileName(addon.Jar);
                Add("addon/"+addonName, addon.Jar, addon.Sha256);
            }
            profiles.Add(item.Id,new(store.Index(files),probe.JavaMajor,cap.Core,cap.Upstream,cap.Fingerprint,
                cap.Addon,addonName,"server-v1"));
        }
        File.Copy(inputs.Csv,Path.Combine(output,"matrix.csv"));
        File.Copy(inputs.Manifest,Path.Combine(output,"release.json"));
        string catalog = Path.Combine(output,"catalog.json");
        var index = new EnvironmentIndex(1,release.ReleaseVersion,selected.PlanHash,selected.ManifestHash,profiles);
        using (var stream = File.Open(catalog,FileMode.CreateNew,FileAccess.Write))
            JsonSerializer.Serialize(stream,index,Protocol.Json);
        var checkedRuntime = MatrixRuntime.Open(request,catalog,ct);
        if (checkedRuntime.Ready != profiles.Count) throw new InvalidDataException("导入后的托管驱动数量不一致");
        var report = new CatalogReport(catalog,CompatPlan.Digest(catalog),selected.Items.Length,store.Count,
            profiles.Keys.ToArray(),missing);
        using (var stream = File.Open(Path.Combine(output,"import.json"),FileMode.CreateNew,FileAccess.Write))
            JsonSerializer.Serialize(stream,report,CompatPlan.Json);
        return report;
    }
}
