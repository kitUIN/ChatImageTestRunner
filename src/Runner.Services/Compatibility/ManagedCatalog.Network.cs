using System.Text.Json;
using System.Text.RegularExpressions;
using Runner.Core;
using Runner.Minecraft;

namespace Runner.Services.Compatibility;

public static partial class ManagedCatalog
{
    internal static bool Heads(MatrixItem item) =>
        item is {Kind:"native",Case:"K02",Layer:"L4",ClientLoader:"NeoForge",ClientTarget:"Chat Heads 0.15.9"} &&
        item.PlanId==item.Client && (item is {PlanId:"V49",Minecraft:"1.21",ClientBuild:"21.0.167"} ||
                                    item is {PlanId:"V50",Minecraft:"1.21.1",ClientBuild:"21.1.269"});
    internal static readonly Dictionary<string,string> HeadFiles=new() {
        ["heads-control.jar"]="8459bda19f9dbbf1171f0e575ccd4573ee158e16e5ee74a8164dad026aced543",
        ["heads-visual.jar"]="1025035c821c91adba144fe3a640bc60039d3f8cb440132bbdbb2696bd442dcf",
        ["chat_heads.jar"]="097f635a05e049c2e7b5636d2f171a48ac5973a424fd1ec56dd97df931b9984f"
    };
    internal sealed record StyleControl(string Control,string Visual,string Mc,string Target,string Addon,string File);
    internal static readonly Dictionary<string,StyleControl> Styles=LoadStyles();
    private static Dictionary<string,StyleControl> LoadStyles()
    {
        using var stream=typeof(ManagedCatalog).Assembly.GetManifestResourceStream("controls.style.json")!;
        return JsonSerializer.Deserialize<Dictionary<string,StyleControl>>(stream,Protocol.Json)!;
    }
    internal static bool Styled(MatrixItem item) =>
        item is {Kind:"native",Case:"K04",Layer:"L4",ClientLoader:"Fabric",ClientBuild:"0.20.1"} &&
        item.PlanId==item.Client && Styles.TryGetValue(item.PlanId,out var control) &&
        item.ServerTarget==control.Target && item.Minecraft==control.Mc;
    internal sealed record NcrControl(string Loader,string Build,string Mc,string Sha256,string Target,string Addon,string File);
    internal static readonly Dictionary<string,NcrControl> Ncr=LoadNcr();
    private static Dictionary<string,NcrControl> LoadNcr()
    {
        using var stream=typeof(ManagedCatalog).Assembly.GetManifestResourceStream("controls.ncr.json")!;
        return JsonSerializer.Deserialize<Dictionary<string,NcrControl>>(stream,Protocol.Json)!;
    }
    internal static bool Reports(MatrixItem item) =>
        item is {Kind:"native",Case:"K03",Layer:"L4"} && item.PlanId==item.Client &&
        Ncr.TryGetValue(item.PlanId,out var control) && item.ServerTarget==control.Target &&
        item.Minecraft==control.Mc && item.ClientLoader==control.Loader && item.ClientBuild==control.Build;
    internal static bool SupportsChatPlugin(MatrixItem item) =>
        item is {Kind:"hybrid", PlanId:"V41A",Layer:"L4",Case:"K17",Server:"Arclight",Build:"Trials/1.0.6",
            Minecraft:"1.20.1",ServerTarget:"模组 / 插件 / 双装 + TrChat 2.5.2",Client:"V41",ClientLoader:"Forge",ClientBuild:"47.3.22"} ||
        item is {Kind:"plugin", PlanId:"P11",Layer:"L4",Case:"K13" or "K17",Server:"Paper",Build:"#196",
            Minecraft:"1.20.1",ServerTarget:"ChatImage Bukkit 2.0.0 + EssentialsX / Chat 2.20.1"} &&
        (item is {Client:"V09",ClientLoader:"Fabric",ClientBuild:"0.20.1"} ||
         item is {Client:"V41",ClientLoader:"Forge",ClientBuild:"47.4.32"}) ||
        item is { Kind:"plugin", PlanId:"P25" or "L25", Layer:"L4", Case:"K13" or "K17",
            Minecraft:"1.21.8", Client:"V23", ClientLoader:"Fabric", ClientBuild:"0.20.1" } &&
        (item is { Server:"Leaves", Build:"#138", ServerTarget:"ChatImage Bukkit 2.0.0 + SweetChat 1.0.8" } ||
            item is { Server:"Paper", Build:"#60", ServerTarget:"ChatImage Bukkit 2.0.0 + EssentialsX / Chat 2.21.2" });

    internal static bool SupportsNetwork(MatrixItem item) =>
        NativeRecoveryCases.Accepts(item) || SupportsChatPlugin(item) || Reports(item) || Styled(item) || Heads(item) ||
        item is { Layer:"L4", Client:not null, ClientLoader:"Fabric" or "Forge" or "NeoForge" } &&
        (item.Kind=="native" && item.Case is "network" or "network-full" || item.Kind=="hybrid" &&
            item.Case is "network" or "K18" or "K16" &&
            HybridCore.Plugin(item.Server,item.Minecraft,item.Build,item.Platform,"") != null);

    // The portable client tree is produced by the offline importer. It never
    // specifies server executables, commands, products, deployment or consent.
    private sealed partial class NetworkInventory
    {
        private sealed record Client(string Minecraft,string Loader,string Build,string ClientId,int Java,Artifact Files);
        private sealed record Bundle(int Version,Dictionary<string,Client> Profiles,Dictionary<string,string> Missing);
        private readonly Bundle bundle;
        private readonly ContentStore store;
        private readonly string objects;
        private readonly CancellationToken ct;
        private readonly Dictionary<string,RuntimeFile[]> cached=[];

        internal NetworkInventory(ContentStore store,string file,string expected,CancellationToken ct)
        {
            this.ct=ct;
            this.store=store;
            objects=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!,"objects");
            if (new Uri(Path.GetFullPath(file)).IsUnc || new FileInfo(file).Length is <=0 or >4194304)
                throw new InvalidDataException("无效客户端清单");
            byte[] bytes=File.ReadAllBytes(file);
            if (Protocol.Hash(bytes)!=expected) throw new InvalidDataException("客户端清单摘要变化");
            bundle=JsonSerializer.Deserialize<Bundle>(bytes,Protocol.Json)!;
            if (bundle.Version!=1 || bundle.Profiles.Count>4096) throw new InvalidDataException("客户端清单版本无效");
        }

        private RuntimeFile[] ReadClient(Client client)
        {
            client.Files.Validate();
            string key=client.Files.Sha256;
            if (cached.TryGetValue(key,out var ready)) return ready;
            var input=Path.Combine(objects,key);
            if (new FileInfo(input).Length!=client.Files.Size || client.Files.Size>16777216)
                throw new InvalidDataException("客户端清单大小无效");
            var raw=File.ReadAllBytes(input);
            if (Protocol.Hash(raw)!=key) throw new InvalidDataException("客户端文件锁变化");
            var entries=JsonSerializer.Deserialize<RuntimeFile[]>(raw,Protocol.Json)!;
            if (entries.Length is 0 or > 100000) throw new InvalidDataException("客户端依赖数量无效");
            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (!Protocol.IsSha(entry.Sha256) ||
                    !(entry.Path is "expiry.jar" or "client.json" or "observer.jar" or "observer.json" or "CIPlayerTrace.jar" or "standalone.jar"
                         or "style-visual.jar" or "style-control.jar" || HeadFiles.ContainsKey(entry.Path) ||
                    entry.Path.Split('/')[0] is "game" or "py" or "api" or "assets" or "partner" ||
                    entry.Path.StartsWith($"j{client.Java}/",StringComparison.Ordinal)) ||
                    entry.Path.Contains('\\') || entry.Path.Split('/').Any(p=>p is ".." or "." or "") ||
                    store.Add(Path.Combine(objects,entry.Sha256),entry.Sha256).Size!=entry.Size)
                    throw new InvalidDataException("网络客户端清单含非运行资源或摘要不符");
            }
            cached.Add(key,entries);
            return entries;
        }

        internal Profile Export(MatrixItem item,string products,MatrixRuntime runtime,string? observer)
        {
            string key=item.PlanId=="P11"?item.PlanId+"."+item.Client:
                item.Kind=="hybrid" && item.Case=="K17"?item.PlanId+".K17":item.PlanId;
            if (!bundle.Profiles.TryGetValue(key,out var client))
                throw new InvalidDataException(bundle.Missing.GetValueOrDefault(key) ?? "没有对应版本的图形客户端及观察器锁");
            if (client.ClientId!=item.Client || client.Minecraft!=item.Minecraft || client.Loader!=item.ClientLoader ||
                client.Build!=item.ClientBuild || client.Java is not (8 or 17 or 21 or 25))
                throw new InvalidDataException("客户端安装与锁定运行版本不符");
            var files=ReadClient(client).Where(f=>(f.Path!="expiry.jar" || item.Case=="R06") &&
                (f.Path!="standalone.jar" || Reports(item)) &&
                (!HeadFiles.ContainsKey(f.Path)||Heads(item)) &&
                (!f.Path.StartsWith("style-",StringComparison.Ordinal) || Styled(item))).ToList();
            if (NativeRecoveryCases.Accepts(item))
                NativeRecoveryCases.CheckObserver(item, files, objects);
            var probe=runtime.ServerProbe(item.PlanId+".mod-server") ?? runtime.ServerProbe(item.PlanId) ??
                throw new InvalidDataException("缺少同一服务器的安装清单");
            if (probe.Addon!=null || probe.PluginHash!=null)
                throw new InvalidDataException("原生联机基线须使用单装环境");
            if (item.Kind=="hybrid")
            {
                var core=HybridCore.Plugin(item.Server,item.Minecraft,item.Build,item.Platform,runtime.Release)
                    ?? throw new InvalidDataException("混合服版本未锁定");
                probe=probe with {Hybrid=core,ObserverSource=observer};
                if (files.SingleOrDefault(f=>f.Path=="CIPlayerTrace.jar")?.Sha256 !=
                    "264660ac66f20cccc2409933586a59973d5fc8a5ca4f3df5b65099f3a2bd203f")
                    throw new InvalidDataException("缺少可信的混合服玩家频道观察器");
            }
            string installation=probe.InspectInstallation(ct);
            void Add(string name,string source,string? sha=null)
            {
                ct.ThrowIfCancellationRequested();
                var file=store.Add(source,sha);
                files.Add(new(name,file.Sha256,file.Size));
            }
            foreach(var name in probe.RuntimeFiles())
                Add("server/"+name, name=="HyObserver.jar" && observer!=null ? observer : Path.Combine(probe.Installation,name));
            foreach(var name in JavaFiles(probe.JavaHome))
                Add("server-jdk/"+name,Path.Combine(probe.JavaHome,name));
            foreach(var (jar,sha) in item.Jars.Zip(item.JarHashes)) Add("mods/"+jar,Path.Combine(products,jar),sha);
            var control=Reports(item)?Ncr[item.PlanId]:null;
            if(control!=null)
            {
                if(item.PlanId is "V04" or "V37")
                    throw new InvalidDataException("NCR 的原配置 demandOnClient=true 与服务端单装不相容，需要另行确认安装拓扑");
                var target=runtime.ServerProbe(item.PlanId)?.Addon;
                if (target==null || target.Sha256!=control.Addon || Path.GetFileName(target.Jar)!=control.File ||
                    files.SingleOrDefault(f=>f.Path=="standalone.jar")?.Sha256!=control.Sha256)
                    throw new InvalidDataException("未安装匹配的 NCR 服务端模组或独立 G2 客户端");
                Add("addon/"+control.File,target.Jar,control.Addon);
            }
            var style=Styled(item)?Styles[item.PlanId]:null;
            if(style!=null)
            {
                var target=runtime.ServerProbe(item.PlanId)?.Addon;
                if(target==null || target.Sha256!=style.Addon || Path.GetFileName(target.Jar)!=style.File ||
                    files.SingleOrDefault(f=>f.Path=="style-visual.jar")?.Sha256!=style.Visual ||
                    files.SingleOrDefault(f=>f.Path=="style-control.jar")?.Sha256!=style.Control)
                    throw new InvalidDataException("缺少精确的 Styled Chat 模组或两个独立界面观察器");
                Add("addon/"+style.File,target.Jar,style.Addon);
            }
            if(Heads(item) && HeadFiles.Any(p=>files.SingleOrDefault(f=>f.Path==p.Key)?.Sha256!=p.Value))
                throw new InvalidDataException("缺少 Chat Heads 0.15.9 或独立的皮肤观察器");
            var cfg=store.Json(new {
                heads=Heads(item)?HeadFiles:null,
                ncr=control,style,
                itemHash=Protocol.Digest(item),installation,probe.Loader,probe.LoaderVersion,probe.JavaMajor,probe.Protocol,
                probe.StatusName,header=probe.Hybrid?.Header, release=runtime.Release,
                files=files.Where(f=>f.Path.StartsWith("server/",StringComparison.Ordinal)).ToDictionary(f=>f.Path[7..],f=>f.Sha256),
                observer=files.Single(f=>f.Path=="observer.jar").Sha256,
                trace=files.SingleOrDefault(f=>f.Path=="CIPlayerTrace.jar")?.Sha256,
                partners=files.Where(f=>f.Path.StartsWith("partner/",StringComparison.Ordinal)).ToDictionary(f=>f.Path[8..],f=>f.Sha256)
            });
            files.Add(new("network.json",cfg.Sha256,cfg.Size));
            return new(store.Index(files),client.Java,Driver:"network-v1");
        }
    }
}
