using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Runner.Core;
using Runner.Minecraft;

namespace Runner.Services.Compatibility;

public static partial class ManagedCatalog
{
    private sealed record HistoryLock(string Single,string Visual);
    private static readonly Dictionary<string,HistoryLock> HistoryPins=LoadHistory();
    private static Dictionary<string,HistoryLock> LoadHistory()
    {
        using var stream=typeof(ManagedCatalog).Assembly.GetManifestResourceStream("controls.k08.json")!;
        return JsonSerializer.Deserialize<Dictionary<string,HistoryLock>>(stream,Protocol.Json)!;
    }
    internal static bool History(MatrixItem item) =>
        item is { Case:"K08", Kind:"native", Layer:"L2", ClientLoader:"Fabric",ClientBuild:"0.20.1" } &&
        item.PlanId==item.Client && HistoryPins.ContainsKey(item.PlanId) &&
        Controls.TryGetValue(item.PlanId,out var fixture) && item.ClientTarget==fixture.Target &&
        item.Minecraft==fixture.Mc && item.Conditions.Split('。')[0]=="API "+fixture.Api;

    internal static Dictionary<string,string> HistoryAddons(MatrixItem item)=>Controls[item.PlanId].Addons
        .Where(e=>!e.Key.StartsWith("chat_heads-",StringComparison.Ordinal)).ToDictionary();
    internal const string ShaderPack="8b7e4c4a66d3e841d8a6ab1e1c815bdd1c6b68112682050e73f27582b6d39220";
    internal static bool Menu(MatrixItem item) =>
        item is {Kind:"native",Layer:"L2",PlanId:"V23",Client:"V23",ClientLoader:"Fabric",ClientBuild:"0.20.1",
            Minecraft:"1.21.8",ClientTarget:"Mod Menu 15.0.2",Case:"K01" or "K05"};
    internal static bool Renderer(MatrixItem item) =>
        item is { Kind:"native", Layer:"L2", ClientLoader:"Fabric", ClientBuild:"0.20.1" } &&
        item.Client==item.PlanId &&
        (item is {PlanId:"V24", Minecraft:"1.21.9", ClientTarget:"Sodium mc1.21.10-0.7.3-fabric",Case:"K01" or "K10"} ||
         item is {PlanId:"V25", Minecraft:"1.21.10",ClientTarget:"Iris 1.9.7+1.21.10-fabric + Sodium mc1.21.10-0.7.3-fabric",
            Case:"K01" or "K10" or "K11"});
    internal static (string Single, string Visual) RenderPins(string key)=>key switch
    {
        _ when HistoryPins.TryGetValue(key,out var history)=>(history.Single,history.Visual),
        "V23"=>("e0fac381acdc85617add6a34311069ef553aa2b7b4ac391d4817126baf3fef88",
            "7dcbada80f81735f7d14767e889cd108dc5e23bcb6ad0fe05c2aaba64063f6c0"),
        "V24"=>("c844cc3ec6036f361f238e8a69e57733e0065d5c3056aa7691097540e9b1c2d9",
            "e7cb35e6739ec17f17d68450058f385343db3278fea4bf5e6a72547be451fe08"),
        "V25"=>("b731d6e7c3592ce7b9a2a3fed5d1d562eadef30abd2cb6712a38e0433b6afa33",
            "0cf0f8bf0cf444b9a3a6a464f501fae78565ae7b75df1f1e5126f3419249772a"),
        _=>throw new InvalidDataException("未锁定渲染对照")
    };
    internal sealed record FabricLock(string Sha,string Mc,string Target,string Api,
        Dictionary<string,string> Addons,Dictionary<string,string> Mods);
    internal static readonly Dictionary<string,FabricLock> Controls=ReadControls();
    private static Dictionary<string,FabricLock> ReadControls()
    {
        using var stream=typeof(ManagedCatalog).Assembly.GetManifestResourceStream("controls.k01.json")!;
        return JsonSerializer.Deserialize<Dictionary<string,FabricLock>>(stream,Protocol.Json)!;
    }
    internal static bool SupportsFabric(MatrixItem item) =>
        Renderer(item) || History(item) || Menu(item) ||
        item is { Kind:"native",Layer:"L2",ClientLoader:"Fabric",ClientBuild:"0.20.1" } &&
        item.PlanId==item.Client && (item.Case is "single" or "single-minimal" && Regex.IsMatch(item.PlanId,@"\AV(0[1-9]|[12]\d|30)\z") ||
            item.Case=="K01" && Controls.TryGetValue(item.PlanId,out var fixture) &&
            item.Minecraft==fixture.Mc && item.ClientTarget==fixture.Target &&
            item.Conditions.Split('。')[0]=="API "+fixture.Api);

    // The v1 registry is a source of immutable file identities only. Program, Python
    // script, old build manifest and test code are never materialized or executed.
    private sealed class ClientInventory
    {
        private sealed record Pin(string Path,string Sha256);
        private readonly Dictionary<string,Dictionary<string,Pin>> profiles=[];
        private readonly List<RuntimeFile> python=[];
        private readonly ContentStore store;
        private readonly CancellationToken ct;

        internal ClientInventory(ContentStore store,string registry,string runtime,string expected,CancellationToken ct)
        {
            this.store=store;
            this.ct=ct;
            if (new FileInfo(registry).Length > 16777216 || new FileInfo(runtime).Length > 4194304)
                throw new InvalidDataException("运行库或安装清单过大");
            using var doc=JsonDocument.Parse(File.ReadAllBytes(registry),new JsonDocumentOptions{AllowDuplicateProperties=false});
            if (doc.RootElement.GetProperty("version").GetInt32()!=1) throw new InvalidDataException("客户端安装清单版本不匹配");
            foreach (var entry in doc.RootElement.GetProperty("drivers").EnumerateArray())
            {
                var keys=entry.GetProperty("items");
                if (keys.GetArrayLength()!=1 || keys[0].GetString() is not { } id ||
                    !Regex.IsMatch(id,@"\AV\d\d\.(single|K01|K08)\.V\d\d\z")) continue;
                var pins=entry.GetProperty("inputs").Deserialize<Dictionary<string,Pin>>(Protocol.Json)!;
                profiles.Add(id,pins);
            }
            byte[] catalog=File.ReadAllBytes(runtime);
            if (Protocol.Hash(catalog)!=expected) throw new InvalidDataException("受信解释器目录摘要不符");
            var index=JsonSerializer.Deserialize<EnvironmentIndex>(catalog,Protocol.Json)!;
            var source=index.Profiles.FirstOrDefault(pair=>pair.Key.Contains(".K16.",StringComparison.Ordinal)).Value;
            if (index.Version!=1 || source?.Files==null || !Protocol.IsSha(source.Files.Sha256) || source.Files.Size is <=0 or >16777216)
                throw new InvalidDataException("未在受信目录中找到解释器清单");
            string objects=Path.Combine(Path.GetDirectoryName(Path.GetFullPath(runtime))!,"objects");
            var manifest=File.ReadAllBytes(Path.Combine(objects,source.Files.Sha256));
            if (manifest.Length!=source.Files.Size || Protocol.Hash(manifest)!=source.Files.Sha256)
                throw new InvalidDataException("受信解释器清单哈希不符");
            foreach (var entry in JsonSerializer.Deserialize<RuntimeFile[]>(manifest,Protocol.Json)!)
            {
                ct.ThrowIfCancellationRequested();
                if (!entry.Path.StartsWith("py/",StringComparison.Ordinal)) continue;
                if (!Protocol.IsSha(entry.Sha256) || store.Add(Path.Combine(objects,entry.Sha256),entry.Sha256).Size!=entry.Size)
                    throw new InvalidDataException("受信解释器文件不符");
                python.Add(entry);
            }
            if (!python.Any(p=>p.Path=="py/python.exe") || !python.Any(p=>p.Path=="py/runtime.json"))
                throw new InvalidDataException("受信目录缺少托管 Python");
        }

        internal Profile Export(MatrixItem item,string products)
        {
            bool renderer=Renderer(item) || Menu(item);
            bool minimal = item.Case == "single-minimal";
            string sourceId = minimal ? $"{item.PlanId}.single.{item.PlanId}" :
                renderer ? $"{item.PlanId}.K01.{item.PlanId}" : item.Id;
            if (!profiles.TryGetValue(sourceId,out var pins)) throw new InvalidDataException("缺少客户端文件锁");
            var list=new List<RuntimeFile>(python);
            void Add(string relative,string path,string? digest=null)
            {
                ct.ThrowIfCancellationRequested();
                var value=store.Add(path,digest);
                list.Add(new(relative,value.Sha256,value.Size));
            }
            void PinFile(string key,string name)
            {
                var pin=pins[key];
                if (!Protocol.IsSha(pin.Sha256) || !Path.IsPathFullyQualified(pin.Path))
                    throw new InvalidDataException("客户端锁摘要或文件位置无效 "+key);
                Add(name,pin.Path,pin.Sha256);
            }
            string release=Path.Combine(products,item.Jars.Single());
            Add("mods/"+item.Jars[0],release,item.JarHashes.Single());
            var java=Path.GetDirectoryName(pins["release"].Path)!;
            int major=Version.Parse(item.Minecraft).Major>=26 ? 25 : Version.Parse(item.Minecraft)>=new Version(1,20,4) ? 21 : 17;
            if (CompatPlan.Digest(Path.Combine(java,"release"))!=pins["release"].Sha256 ||
                CompatPlan.Digest(Path.Combine(java,"bin","java.exe"))!=pins["java.exe"].Sha256 ||
                !Regex.IsMatch(File.ReadAllText(Path.Combine(java,"release")), $"(?m)^JAVA_VERSION=\"{major}[.\"]"))
                throw new InvalidDataException("客户端 JDK 版本或摘要不同");
            foreach (var name in JavaFiles(java)) Add($"j{major}/"+name,Path.Combine(java,name));
            string observer=pins["probe.jar"].Sha256;
            var control=item.Case=="K01"&&!renderer?Controls[item.PlanId]:null;
            if (control!=null && observer!=control.Sha)
                throw new InvalidDataException("K01 观察器不是独立三组版本");
            PinFile("probe.jar","observer.jar");
            if (renderer || History(item))
            {
                var expected=RenderPins(item.PlanId);
                if (observer!=expected.Single || pins["visual.jar"].Sha256!=expected.Visual)
                    throw new InvalidDataException("渲染观察器与当前分支不符");
                PinFile("visual.jar","visual.jar");
                if(item.PlanId=="V25")
                {
                    if(pins["shader.zip"].Sha256!=ShaderPack) throw new InvalidDataException("中性着色器版本不符");
                    PinFile("shader.zip","NeutralV25.zip");
                }
            }
            PinFile("client","game/client.jar");
            string api=Path.GetFileName(pins["api"].Path);
            if (!api.StartsWith("fabric-api-",StringComparison.Ordinal) || !api.EndsWith(".jar",StringComparison.Ordinal))
                throw new InvalidDataException("Fabric API 文件名无效");
            if (!minimal) PinFile("api","api/"+api);
            string index=Path.GetFileNameWithoutExtension(pins["index"].Path);
            PinFile("index","assets/indexes/"+index+".json");
            var spec=pins["runtime.json"];
            if (CompatPlan.Digest(spec.Path)!=spec.Sha256) throw new InvalidDataException("客户端配置摘要不同");
            using var config=JsonDocument.Parse(File.ReadAllBytes(spec.Path));
            var shape=config.RootElement;
            if (item.PlanId=="V09" ? shape.GetProperty("id").GetString()!=item.Minecraft :
                shape.GetProperty("id").GetString()!=item.PlanId || shape.GetProperty("mc").GetString()!=item.Minecraft ||
                shape.GetProperty("api").GetString()!=pins["api"].Sha256 || shape.GetProperty("index").GetString()!=index)
                throw new InvalidDataException("客户端 MC 或 API 与安装配置不同");
            string clientSha=item.PlanId=="V09" ? shape.GetProperty("downloads").GetProperty("client").GetProperty("sha1").GetString()! :
                shape.GetProperty("client_sha1").GetString()!;
            string indexSha=item.PlanId=="V09" ? shape.GetProperty("assetIndex").GetProperty("sha1").GetString()! :
                shape.GetProperty("index_sha1").GetString()!;
            static void CheckSha1(string path,string expected)
            {
                using var stream=File.OpenRead(path);
                if (Convert.ToHexStringLower(SHA1.HashData(stream))!=expected)
                    throw new InvalidDataException("游戏客户端或资源与上游清单不符");
            }
            CheckSha1(pins["client"].Path,clientSha);
            CheckSha1(pins["index"].Path,indexSha);
            using var assets=JsonDocument.Parse(File.ReadAllBytes(pins["index"].Path));
            var names=new HashSet<string>();
            var folder=Directory.GetParent(pins["index"].Path)!.Parent!.FullName;
            foreach (var asset in assets.RootElement.GetProperty("objects").EnumerateObject())
            {
                if (asset.Name.Contains("/sounds/") || Path.GetExtension(asset.Name).ToLowerInvariant() is ".ogg" or ".mp3" or ".wav" or ".flac") continue;
                string sha=asset.Value.GetProperty("hash").GetString()!;
                if (!Regex.IsMatch(sha,@"\A[a-f0-9]{40}\z")) throw new InvalidDataException("非法资源哈希");
                if (!names.Add(sha)) continue;
                string name=$"objects/{sha[..2]}/{sha}",path=Path.Combine(folder,name);
                CheckSha1(path,sha);
                Add("assets/"+name,path);
            }
            List<string> cp=[];
            var addons=new Dictionary<string,string>();
            foreach(var key in pins.Keys.Order(StringComparer.Ordinal))
            {
                if (Regex.IsMatch(key,@"\Acp-\d{3}\z"))
                {
                    string path="game/lib/"+key+".jar";
                    PinFile(key,path);
                    cp.Add(path);
                }
                if (Regex.IsMatch(key,@"\Anative-[a-zA-Z0-9_.-]+\.dll\z")) PinFile(key,"game/natives/"+key[7..]);
                if ((item.Case is "K01" or "K08" || renderer) && Regex.IsMatch(key,@"\Aaddon-[a-zA-Z0-9+_.-]+\.jar\z"))
                {
                    PinFile(key,"addon/"+key[6..]);
                    addons.Add(key[6..],pins[key].Sha256);
                }
            }
            if (cp.Count==0 || control!=null && (addons.Count!=control.Addons.Count ||
                control.Addons.Any(pair=>addons.GetValueOrDefault(pair.Key)!=pair.Value)))
                throw new InvalidDataException("游戏依赖或 K01 模组锁不足");
            cp.Add("game/client.jar");
            var cfg=store.Json(new {java=major,api=minimal?null:api,apiHash=minimal?null:pins["api"].Sha256,observer,addons,index,classpath=cp,
                visual=renderer||History(item)?pins["visual.jar"].Sha256:null,shader=renderer && item.PlanId=="V25"?ShaderPack:null,
                client=item.Client,mc=item.Minecraft,loader=item.ClientLoader,build=item.ClientBuild,
                control=History(item)?Controls[item.PlanId]:control});
            list.Add(new("client.json",cfg.Sha256,cfg.Size));
            return new(store.Index(list),major,Driver:"fabric-"+item.Case);
        }
    }
}
