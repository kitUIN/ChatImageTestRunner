using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Runner.Core;

namespace Runner.Services.Compatibility;

public sealed partial class ManagedScope
{
    // These 2026-v1 archives predate the matrix lease format. Never manufacture
    // a modern receipt, three control groups or a current execution from them.
    private void ImportServers(string path,JsonElement root)
    {
        var source=Path.Combine(Path.GetDirectoryName(path)!,"evidence.zip");
        var file=new FileInfo(source);
        Require(file.Exists && file.Length is >0 and <= 134217728 &&
            !file.Attributes.HasFlag(FileAttributes.ReparsePoint),"需要原版专服 evidence.zip");
        using var zip=ZipFile.OpenRead(source);
        var index=zip.Entries.ToDictionary(e=>e.FullName);
        byte[] Read(string key,int limit)
        {
            Require(index.TryGetValue(key,out var entry) && entry.Length>0 && entry.Length<=limit,
                "缺少或过大的专服证据 "+key);
            var bytes=new byte[entry!.Length];
            using var stream=entry.Open();
            stream.ReadExactly(bytes);
            return bytes;
        }
        var plans=new Dictionary<string,JsonElement>();
        bool retest=root.TryGetProperty("sha256",out var digests);
        void Attempt(JsonElement row,string set)
        {
            string id=Text(row,"id"),status=Text(row,"status");
            if (status is not ("PASS" or "PARTIAL" or "FAIL") || !items.TryGetValue(id,out var item)) return;
            var at=row.GetProperty("started").GetDateTimeOffset();
            if (status=="FAIL")
            {
                Add(id,new("legacy-attempt",status,[],null,at,"原版尝试，保留原失败"));
                return;
            }
            string key=retest ? $"{set}/{id}/server-check.json" : Text(row,"receipt");
            var bytes=Read(key,65536);
            string hash=Protocol.Hash(bytes);
            Require(Flag(row,"runnerHashVerified") && hash==Text(row,"sha256") &&
                (!retest || hash==Text(digests,key)),"专服历史收据摘要不符 "+id);
            string planKey=retest ? set+"/plan.json" : $"{set}/batches/{Text(row,"batch")}/plan.json";
            if (!plans.TryGetValue(planKey,out var plan))
            {
                var raw=Read(planKey,1048576);
                Require(!retest || Protocol.Hash(raw)==Text(digests,planKey),"专服历史计划摘要不符");
                using var snapshot=JsonDocument.Parse(raw,JsonOptions);
                plans.Add(planKey,plan=snapshot.RootElement.Clone());
            }
            var original=plan.GetProperty("items").EnumerateArray().Single(p=>Text(p,"id")==id);
            Require(Protocol.IsSha(Text(original,"installationHash")) &&
                (retest || Text(original,"installationHash")==Text(row,"installationSha256")) &&
                Text(original,"kind")==item.Kind && Text(original,"server")==item.Server &&
                Text(original,"minecraft")==item.Minecraft && Text(original,"build")==item.Build,
                "专服计划环境或原始安装指纹不符 "+id);
            using var doc=JsonDocument.Parse(bytes,JsonOptions);
            var receipt=doc.RootElement;
            string[] hashes=item.Kind=="hybrid" ? [Text(receipt,"modHash"),Text(receipt,"pluginHash")] :
                [Text(receipt,"modHash")];
            Require(hashes.All(Protocol.IsSha) && Text(row,"instance")==Text(receipt,"id"),"专服成品或实例无效 "+id);
            if (Text(original,"target")!=item.ServerTarget)
            {
                Add(id,new("legacy-server","ENVIRONMENT_CHANGED",hashes,hash,at));
                return;
            }
            var addon=receipt.GetProperty("addonHash").GetString();
            var core=receipt.GetProperty("bukkit");
            string? coreHash=null,upstream=null;
            if (item.Kind=="plugin")
            {
                coreHash=Text(core,"coreHash");
                upstream=Text(core,"upstreamHash");
                Require(Text(core,"name")==item.Server && Text(core,"version")==release,"原始插件或核心不同");
            }
            else Require(core.ValueKind==JsonValueKind.Null,"原始服务端类型不符");
            var frozen=item with {JarHashes=hashes};
            var candidate=new MatrixCapability(Protocol.Digest(frozen),Text(original,"installationHash"),true,
                addon,coreHash,upstream);
            Require(candidate.ValidFor(frozen,Protocol.Digest(frozen)),"原始专服部署不符 "+id);
            var probe=candidate.Reconstruct(frozen,release);
            var launches=receipt.GetProperty("launches");
            Require(Text(receipt,"loader")==probe.Loader && Text(receipt,"loaderVersion")==probe.LoaderVersion &&
                Text(receipt,"minecraft")==probe.Minecraft && Flag(receipt,"arclight")==probe.Arclight &&
                receipt.GetProperty("pluginHash").GetString()==probe.PluginHash &&
                receipt.GetProperty("addon").GetString()==probe.Addon?.Name && Text(receipt,"status")==status &&
                launches.GetArrayLength()==2,"原始专服模组、复启或加载器不符 "+id);
            bool passed=true;
            var first=launches[0];
            Require(Number(first,"pid")!=Number(launches[1],"pid") && first.GetProperty("previousLevel").ValueKind==JsonValueKind.Null &&
                Text(first,"savedLevel")==Text(launches[1],"previousLevel"),"专服复启或读档不符 "+id);
            for(int i=0;i<2;i++)
            {
                var launch=launches[i];
                Require(Number(launch,"round")==i+1 && Number(launch,"pid")>0 && Number(launch,"port") is >0 and <=65535 &&
                    Number(launch,"port")==Number(first,"port") && Number(launch,"marker")>0 &&
                    Number(launch,"marker")==Number(first,"marker") && Text(launch,"version")==probe.StatusName &&
                    Number(launch,"protocol")==probe.Protocol && Protocol.IsSha(Text(launch,"savedLevel")) &&
                    Number(launch,"exitCode")==0 && Flag(launch,"pluginDisabled")== (probe.PluginHash!=null),
                    "原始专服世界、协议或退出状态不符 "+id);
                if (item.Kind=="plugin")
                    Require(Guid.TryParse(Text(launch,"worldId"),out var world) && world!=Guid.Empty &&
                        Text(launch,"worldId")==Text(first,"worldId"),"原始 K15 世界 UUID 不符");
                if (Flag(launch,"signal") && addon!=null)
                    Require(Flag(launch,"addonLoaded") && (probe.Addon?.Name!="No Chat Reports" ||
                        launch.GetProperty("preventsChatReports").ValueKind==JsonValueKind.True),
                        "原始服务端模组信号不足 "+id);
                passed &= Flag(launch,"signal");
            }
            Require((status=="PASS")==passed,"历史收据结论与实际信号矛盾");
            Add(id,new("legacy-server",status,hashes,hash,at,"仅原专服范围，未重放原始事件"));
        }
        if (retest)
        {
            foreach(var set in root.GetProperty("runs").EnumerateObject())
                foreach(var row in set.Value.GetProperty("rows").EnumerateArray()) Attempt(row,set.Name);
        }
        else
        {
            foreach(var r in root.GetProperty("rows").EnumerateArray())
                foreach(var row in r.GetProperty("attempts").EnumerateArray()) Attempt(row,Text(row,"plan"));
        }
    }
}
