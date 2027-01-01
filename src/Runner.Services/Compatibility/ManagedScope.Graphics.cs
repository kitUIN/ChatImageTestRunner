using System.Text.Json;
using System.Text.RegularExpressions;
using Runner.Core;
using Runner.Minecraft;

namespace Runner.Services.Compatibility;

public sealed partial class ManagedScope
{
    // The early in-game reports have no matrix leases. Validate the original
    // deployment files, events and image bytes and keep their provenance distinct.
    private sealed record Segment(string Id,string Mode,string Through,string Run,string World,
        string Client,string Server,string? Plugin,DateTimeOffset At,string Evidence);

    private void ImportGraphics(string csv,JsonElement root,CancellationToken ct)
    {
        var local=Path.Combine(Path.GetDirectoryName(csv)!,"../tests/.local/compat-2125");
        var parts=new List<Segment>();
        var unstable=new HashSet<string>();
        if(root.TryGetProperty("sessions",out var original))
        {
            foreach(var row in original.EnumerateArray())
            {
                var task=Text(row,"task").Split(':');
                if(task[0] is not ("V09" or "V41A"))continue;
                Require(task.Length==4 && (task[0]=="V09" ? task[1]=="Fabric-chat" && task[2]=="baseline" :
                    task[1]=="Forge473" && task[2] is "mod" or "plugin" or "both"),"1.20.1 旧图形任务错误");
                parts.Add(SegmentFrom(Path.Combine(local,"network"),task[0],task[2],task[3],Text(row,"uid"),
                    row.GetProperty("start").GetDateTimeOffset(),ct));
            }
        }
        else
        {
            foreach(var row in root.GetProperty("attempts").EnumerateArray())
            {
                var id=Text(row,"id");
                if(id is not ("V16A" or "V50A"))continue;
                var mode=Text(row,"mode");
                var through=Text(row,"case").Split('/').Last();
                Require(mode is "mod" or "plugin" or "both","未知历史混合服部署");
                var key=id+"."+mode;
                if(Text(row,"status")!="PASS")
                {
                    unstable.Add(key);
                    var branch=id[..3];
                    var itemId=id+"."+(mode=="both"?"K18":mode=="plugin"?"K16":"network")+"."+branch;
                    Add(itemId,new("legacy-attempt",Text(row,"status"),[],null,row.GetProperty("start").GetDateTimeOffset(),
                        "首轮原始记录保留，未归因为产品故障"));
                    continue;
                }
                string group=id=="V16A"?"arc-fabric":"arclight";
                parts.Add(SegmentFrom(Path.Combine(local,"neo",group,"runs"),id,mode,through,Text(row,"run"),
                    row.GetProperty("start").GetDateTimeOffset(),ct));
            }
        }
        foreach (var row in parts.GroupBy(p=>p.Id))
        {
            var id=row.Key;
            var branch=id[..3];
            void Save(string key,Segment[] segments,string[] hashes)
            {
                Require(segments.Select(s=>s.World).Distinct().Count()==segments.Length &&
                    segments.Select(s=>s.Client).Distinct().Count()==1,"混用旧成品或世界");
                var item=items[id+"."+key+"."+branch];
                Require(item.Jars.Length==hashes.Length && hashes.All(Protocol.IsSha),"旧图形分项成品不完整");
                bool repeated=segments.Any(s=>unstable.Contains(id+"."+s.Mode));
                Add(item.Id,new("legacy-graphics",repeated ? "UNSTABLE" : "PASS",hashes,
                    Protocol.Digest(segments.Select(s=>s.Evidence)),segments.Max(s=>s.At),
                    string.Join(",",segments.Select(s=>s.Run))+"，旧版画面与接收缓存索引，未重放为新托管实测"));
            }
            var mod=row.SingleOrDefault(s=>s.Mode is "mod" or "baseline" && s.Through=="N05");
            if(mod!=null) Save("network",[mod],[mod.Client]);
            var dual=row.SingleOrDefault(s=>s.Mode=="both" && s.Through=="N05");
            if(mod!=null && dual!=null)Save("K18",[mod,dual],[mod.Client,dual.Plugin!]);
            var plugin=row.SingleOrDefault(s=>s.Mode=="plugin" && s.Through=="N05");
            var rejoin=row.SingleOrDefault(s=>s.Mode=="plugin" && s.Through=="R01");
            if(plugin!=null && rejoin!=null)
            {
                Require(plugin.Server==rejoin.Server,"混合服 K16 使用不同插件");
                Save("K16",[plugin,rejoin],[plugin.Server,plugin.Client]);
            }
        }
    }

    private Segment SegmentFrom(string root,string id,string mode,string through,string run,DateTimeOffset at,CancellationToken ct)
    {
        Require(Regex.IsMatch(run,@"\A\d{8}-\d{6}-[a-f0-9]{8}\z") && through is "N05" or "R01","旧图形证据编号非法");
        var folder=Path.GetFullPath(Path.Combine(root,run));
        var item=items[id+".network."+id[..3]];
        var documents=new Dictionary<string,string>();
        byte[] FileBytes(string name)
        {
            ct.ThrowIfCancellationRequested();
            var raw=Bytes(Path.Combine(folder,name));
            documents[name]=Protocol.Hash(raw);
            return raw;
        }
        JsonElement Read(string name)
        {
            using var doc=JsonDocument.Parse(FileBytes(name),JsonOptions);
            return doc.RootElement.Clone();
        }
        var session=Read("session.json");
        var server=Read("server.json");
        var verified=Read("verified.json");
        var product=Text(session,"jar_sha256");
        var provider=Text(session,"server_sha256");
        var driver=Text(session,"driver_sha256");
        var world=Text(session,"world");
        var sockets=server.GetProperty("listeners");
        var hasPlugin=mode is "plugin" or "both";
        var names=server.GetProperty("artifacts");
        var plugin=hasPlugin ? names.EnumerateObject().Single(p=>p.Name.StartsWith("plugins/ChatImage-") &&
            p.Name.EndsWith("+bukkit.jar")).Value.GetString():null;
        string loader=id switch { "V09"=>"Fabric-chat","V41A"=>"Forge473",_=>item.ClientLoader! };
        Require(Protocol.IsSha(product) && Protocol.IsSha(driver) && Protocol.IsSha(provider) &&
            Text(session,"connection")=="loopback" && Text(session,"placement")=="local" &&
            Text(session,"authentication")=="offline" && Text(session,"runtime_mc")==item.Minecraft &&
            Text(session,"session_id")==run && Text(session,"branch")==loader && Text(session,"loader_version")==item.ClientBuild &&
            Text(session,"through")==through && Text(server,"id")==id && Text(server,"mc")==item.Minecraft &&
            Text(server,id is "V09" or "V41A" ? "group":"mode")==mode &&
            Text(server,"provider_sha256")==provider && Text(server,"world")==world &&
            Number(server,"exit_code")==0 && Flag(server,"released") && sockets.GetArrayLength()==1 &&
            sockets[0][0].GetString()=="127.0.0.1" && sockets[0][1].GetInt32()==Number(session,"port") &&
            Number(session,"port")==Number(server,"port") && Text(verified,"session_id")==run &&
            Flag(verified,"evidence_complete") && (mode=="plugin" ? provider==plugin : provider==product &&
                Text(names,"mods/"+item.Jars.Single())==product),"图形环境、成品或正常退出记录不同 "+run);
        if(id!="V09")
        {
            var core=HybridCore.Plugin(item.Server,item.Minecraft,item.Build,item.Platform,release)!;
            var channel=server.GetProperty("channel");
            Require(Text(server,"core")==core.CoreSha256 && Guid.TryParse(world,out _) &&
                Text(channel,"present")==hasPlugin.ToString().ToLowerInvariant() &&
                (!hasPlugin || Text(channel,"pluginVersion")==release &&
                    Text(channel,"enabled")== (mode=="plugin"?"true":"false") &&
                    Text(channel,"owned")== (mode=="plugin"?"1":"0") &&
                    Text(channel,"senders")==Text(channel,"owned") && Text(channel,"receivers")==Text(channel,"owned")),
                "混合服插件状态或频道所有权不同 "+run);
            if(id!="V41A") Require(Text(server,"build")==item.Build && Flag(server,"warned")== (mode=="both") &&
                Text(server,"deployment").Contains(mode=="plugin"?"mod=false ownIn=1 ownOut=true":"mod=true ownIn=0 ownOut=false"),
                "混合服观察器身份不同 "+run);
            if(mode=="both" && id=="V41A") Require(File.ReadLines(Path.Combine(folder,"server.log"))
                .Count(line=>line.Contains("ChatImage mod is already loaded. Disabling the Bukkit plugin"))==1,
                "旧双装证据缺少自停警告");
        }
        foreach(var role in new[]{"A","B"})
        {
            var mods=Read(role+".json").GetProperty("mods");
            Require(Text(mods,item.Jars.Single())==product && mods.EnumerateObject().Any(p=>p.Value.GetString()==driver),
                "历史客户端成品与观察器不匹配 "+run);
            var events=System.Text.Encoding.UTF8.GetString(FileBytes("events/"+role+".jsonl"))
                .Split('\n',StringSplitOptions.RemoveEmptyEntries).Select(line=>JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
            var count=through=="R01" && role=="A" ? 3 : 1;
            int messages=through=="R01" ? role=="A" ? 2:0 :3;
            int receive=through=="R01" ? role=="A"?0:2 :3;
            int Count(string type)=>events.Count(e=>Text(e,"type")==type);
            Require(events.All(e=>Text(e,"session_id")==run) && Count("JOINED")==count && Count("HELLO")==count &&
                Count("WELCOME")==count && Count("DISCONNECTED")==count-1 && Count("DRAINED")==count-1 &&
                Count("TEXT_SENT")==1 && Count("TEXT_RECEIVED")==1 && Count("CHAT_SENT")==messages &&
                Count("CHAT_RECEIVED")==receive && Count("STORED")==messages && Count("GET")==receive && Count("EXIT")==1 &&
                events.Where(e=>Text(e,"type")=="DRAINED").All(e=>Flag(e,"draft_unchanged")),
                "旧图形记录中的握手、断点、草稿或消息次数不符 "+run);
        }
        var txs=verified.GetProperty("transmissions");
        Require(txs.GetArrayLength()==(through=="N05"?6:2),"原始双端传输不完整");
        for (int n=0;n<txs.GetArrayLength();n++)
        {
            var tx=txs[n];
            var data=tx.GetProperty("transfer");
            var image=tx.GetProperty("preview");
            var sender=n<3 ? "A":"B";
            var receiver=n<3 ? "B":"A";
            var asset=through=="R01"?"chunks.gif":new[]{"chart.png","loop.gif","chunks.gif"}[n%3];
            var sha=Text(data,"sha256");
            var min=asset=="chunks.gif" ? 2 : 1;
            Require(Text(tx,"sender")==sender && Text(tx,"receiver")==receiver && Text(tx,"asset")==asset &&
                sha==Protocol.Hash(FileBytes($"sources/{sender}/{n+1}/source.bin")) &&
                sha==Protocol.Hash(FileBytes($"cache/{receiver}/{n+1}.bin")) &&
                new[]{"upload","download"}.All(k=>Number(data.GetProperty(k),"chunks")>=min &&
                    Number(data.GetProperty(k),"duplicates")==0) && Flag(image,"passed") &&
                (asset=="chart.png" || Number(image,"ordered_cycles")>=2 && !Flag(image,"possible_stall") &&
                    image.GetProperty("sampling_gaps").GetArrayLength()==0 && image.GetProperty("longest_hold_ms").GetDouble()<=1200),
                "历史画面、缓存、方向或分块不符 "+run);
            var frames=$"frames/{receiver}/{n+1}";
            var samples=System.Text.Encoding.UTF8.GetString(FileBytes(frames+"/frames.csv")).Split('\n',StringSplitOptions.RemoveEmptyEntries);
            Require(samples.Length>=(asset=="chart.png"?3:asset=="loop.gif"?11:35) &&
                samples.All(row=>Regex.IsMatch(row.Split(',')[0],@"\A[a-z0-9-]+\z") &&
                    new FileInfo(Path.Combine(folder,frames,row.Split(',')[0]+".png")) is {Exists:true,Length:>0}),
                "旧帧清单不完整 "+run);
        }
        return new(id,mode,through,run,world,product,provider,plugin,at,Protocol.Digest(documents));
    }
}
