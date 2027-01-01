using System.Text.Json;
using System.Text.RegularExpressions;
using Runner.Build;
using Runner.Core;

namespace Runner.Services.Compatibility;

public sealed record CoverageSource(string Type, string Status, string[] Products, string? Evidence,
    DateTimeOffset? At, string? Detail = null);
public sealed record CoverageItem(MatrixItem Item, string Decision, string? Driver, CoverageSource[] Sources);
public sealed record ScopeReport(string CsvSha256, string ManifestSha256, int Environments, int Total,
    Dictionary<string,int> Counts, int Pending, int AdditionalPrerequisites, int Unsupported,
    Dictionary<string,int> DriverCounts, Dictionary<string,int> ExpandedDriverCounts, string? Output,
    CoverageItem[] Decisions);

/// <summary>Read-only historical evidence comparison. Never starts a runtime or changes an old report.</summary>
public sealed partial class ManagedScope
{
    private readonly Dictionary<string, MatrixItem> items;
    private readonly Dictionary<string, List<CoverageSource>> sources = [];
    private readonly string release;
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties=false, MaxDepth=48 };
    private readonly Dictionary<string,(MatrixItem[] Items,MatrixRow[] Rows)> reports = new(StringComparer.OrdinalIgnoreCase);

    private ManagedScope(MatrixPlan plan, string release)
    {
        items = plan.Items.ToDictionary(i=>i.Id);
        this.release = release;
    }

    private static void Require(bool valid, string reason)
    {
        if (!valid) throw new InvalidDataException(reason);
    }
    private static byte[] Bytes(string path, int max = 16 * 1024 * 1024)
    {
        var file = new FileInfo(path);
        Require(!new Uri(file.FullName).IsUnc && file.Exists && file.Length > 0 && file.Length <= max &&
            !file.Attributes.HasFlag(FileAttributes.ReparsePoint),"历史记录缺失、超限或含链接 "+file.Name);
        return File.ReadAllBytes(file.FullName);
    }
    private static string Text(JsonElement o,string key) => o.GetProperty(key).GetString() ?? throw new InvalidDataException(key);
    private static int Number(JsonElement o,string key) => o.GetProperty(key).GetInt32();
    private static bool Flag(JsonElement o,string key) => o.GetProperty(key).GetBoolean();
    private void Add(string id,CoverageSource source)
    {
        if (!sources.TryGetValue(id,out var list)) sources.Add(id,list=[]);
        list.Add(source);
    }

    public static ScopeReport Compare(string csv, string manifest, IEnumerable<string> histories, string? k16Final,
        string? output, CancellationToken ct, string? catalog = null)
    {
        var plan = MatrixPlan.Load(csv,manifest,null,ct);
        var audit = new ManagedScope(plan,new ReleaseCatalog(manifest).ReleaseVersion);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in histories)
        {
            ct.ThrowIfCancellationRequested();
            string path = Path.GetFullPath(source);
            Require(paths.Add(path),"历史报告重复");
            using var doc = JsonDocument.Parse(Bytes(path),JsonOptions);
            var root = doc.RootElement;
            if (root.TryGetProperty("batch",out var batch) && batch.ValueKind==JsonValueKind.String &&
                root.TryGetProperty("planHash",out _) && root.TryGetProperty("rows",out _))
                audit.ImportMatrix(path);
            else if (root.TryGetProperty("statusByPlanId",out _) || root.TryGetProperty("sha256",out _) && root.TryGetProperty("runs",out _))
                audit.ImportServers(path,root);
            else if (root.TryGetProperty("groups",out _) && root.TryGetProperty("rows",out _))
                audit.ImportHints(root);
            else if (root.TryGetProperty("sessions",out _) && Path.GetFileName(path)=="review.json" ||
                root.TryGetProperty("attempts",out _) && Path.GetFileName(path)=="index.json")
                audit.ImportGraphics(Path.GetFullPath(csv),root,ct);
            else throw new InvalidDataException("不支持的历史记录格式 "+Path.GetFileName(path));
        }
        if (k16Final != null) audit.ImportFinal(Path.GetFullPath(k16Final),ct);
        var decisions = plan.Items.Select(audit.Decide).ToArray();
        var pending = decisions.Where(d=>d.Decision is not ("PLAN_BLOCKED" or "ARTIFACT_BLOCKED" or "VERIFIED" or "HISTORICAL" or "HOLD"))
            .Select(d=>d.Item).ToArray();
        var ids = pending.Select(i=>i.Id).ToHashSet();
        foreach (var item in pending)
            foreach (var id in MatrixRuntime.Prerequisites(item)) ids.Add(id);
        var expanded = plan.Items.Where(i=>ids.Contains(i.Id)).ToArray();
        var request = new ManagedPlan(2,"compatibility-remaining",pending.Select(i=>i.Id).ToArray(),
            Products:MatrixRuntime.ProductPins(expanded),CsvSha256:plan.PlanHash);
        if (catalog!=null && pending.Length>0)
        {
            var actual=MatrixRuntime.Open(request,catalog,ct);
            Require(actual.Plan.ManifestHash==plan.ManifestHash,"目录发行清单与选定清单不同");
            decisions = decisions.Select(d=>ids.Contains(d.Item.Id) && !actual.Missing.ContainsKey(d.Item.Id)
                ? d with {Driver="INVENTORY_ONLY"} : d).ToArray();
        }
        var drivers=decisions.ToDictionary(d=>d.Item.Id,d=>d.Driver?.Split(' ')[0] ?? "BLOCKED");
        Dictionary<string,int> Count(IEnumerable<MatrixItem> selection)=>selection.GroupBy(i=>drivers[i.Id])
            .ToDictionary(g=>g.Key,g=>g.Count());
        bool canWrite = pending.Length>0 && decisions.All(d=>d.Decision is not ("HOLD" or "ARTIFACT_BLOCKED"));
        if (output != null && canWrite)
        {
            Require(request.Products!.Values.All(Protocol.IsSha),"依赖的成品没有有效 SHA-256");
            Require(!new Uri(Path.GetFullPath(output)).IsUnc,"输出必须在本机");
            using var stream = File.Open(output,FileMode.CreateNew,FileAccess.Write);
            JsonSerializer.Serialize(stream,request,Protocol.Json);
        }
        return new(plan.PlanHash,plan.ManifestHash,plan.Items.Select(i=>i.PlanId).Distinct().Count(),plan.Items.Length,
            decisions.GroupBy(d=>d.Decision).ToDictionary(g=>g.Key,g=>g.Count()),pending.Length,expanded.Length-pending.Length,
            expanded.Count(i=>drivers[i.Id]=="NOT_IMPLEMENTED"),Count(pending),Count(expanded),
            canWrite ? output : null,decisions);
    }

    private CoverageItem Decide(MatrixItem item)
    {
        var entries = (sources.GetValueOrDefault(item.Id) ?? []).OrderByDescending(e=>e.At).ToArray();
        CoverageItem Item(string status)=>new(item,status,item.Blocker==null ? ManagedEnvironment.DriverStatus(item) : null,entries);
        if (item.Blocker != null)
            return Item(item.Blocker.Contains("预检受阻",StringComparison.Ordinal) ? "PLAN_BLOCKED" : "ARTIFACT_BLOCKED");
        if (entries.Length==0) return Item("NOT_RUN");
        // A final K16 matrix explicitly pins each historical server/client pair. It
        // cannot qualify a different client build in any other case or environment.
        var baseline = entries.SingleOrDefault(e=>e.Type.StartsWith("K16-",StringComparison.Ordinal));
        if (baseline != null && baseline.Status=="UNVERIFIED") return Item("HOLD");
        var target = baseline?.Products ?? item.JarHashes;
        var exact = entries.FirstOrDefault(e=>e.Products.SequenceEqual(target) && e.Type!="coverage-hint");
        if (exact == null) return Item(entries.Any(e=>e.Products.Length>0) ? "TARGET_CHANGED" : "REVIEW_REQUIRED");
        if (exact.Status=="PASS") return Item(exact.Type=="matrix" ? "VERIFIED" : "HISTORICAL");
        return Item(exact.Status=="UNVERIFIED" ? "HOLD" : exact.Status);
    }

    private (MatrixItem[] Items,MatrixRow[] Rows) ReadMatrix(string path)
    {
        if (reports.TryGetValue(path,out var cached)) return cached;
        var file = new FileInfo(path);
        var folder = file.Directory!;
        Require(file.Name=="summary.json" && folder.Parent?.Name=="reports" &&
            Regex.IsMatch(folder.Name,@"\Amatrix-[a-f0-9]{32}\z"),"需要原数据目录下的矩阵报告");
        string data = folder.Parent!.Parent!.FullName;
        string batch = folder.Name[7..];
        string managed = Path.Combine(data,"managed",batch);
        if (File.Exists(Path.Combine(managed,"submission.json")))
        {
            var result = MatrixResult.Read(data,batch,true);
            using var doc = JsonDocument.Parse(Bytes(Path.Combine(folder.FullName,"plan.json")),JsonOptions);
            Require(Text(doc.RootElement,"release")==release,"历史发行版本不同");
            var frozen = doc.RootElement.GetProperty("plan").Deserialize<MatrixPlan>(CompatPlan.Json)!;
            using var done = JsonDocument.Parse(Bytes(Path.Combine(managed,"completed.json")),JsonOptions);
            var completed = done.RootElement;
            Require(Text(completed,"ticket")==batch && Text(completed,"status")==result.Status &&
                Number(completed,"replayed")==result.Rows.Count(r=>r.Status=="PASS" && r.Lease?.Runtime.BuiltIn==false),
                "托管历史缺少完成事件或原始证据重放");
            cached = (frozen.Items,result.Rows);
        }
        else
        {
            var old = MatrixCheckpoint.FromSummary(path);
            Require(old.Release==release,"断点发行版本不同");
            cached = (old.Items,old.Rows);
        }
        reports.Add(path,cached);
        return cached;
    }

    private void ImportMatrix(string path)
    {
        var report = ReadMatrix(path);
        foreach (var (old,row) in report.Items.Zip(report.Rows))
        {
            if (!items.TryGetValue(old.Id,out var item) || row.Status is "NOT_RUN" or "RUNNING" or "CANCELLED" or "BLOCKED") continue;
            bool match = Protocol.Digest(old with { JarHashes=item.JarHashes }) == Protocol.Digest(item);
            Add(item.Id,new("matrix",!match ? "ENVIRONMENT_CHANGED" : row.Unstable ? "UNSTABLE" : row.Status,
                old.JarHashes,row.EvidenceHash,row.Started,match ? null : "环境、部署、目标或用例变化"));
        }
    }

    private void ImportHints(JsonElement root)
    {
        foreach (var item in items.Values.Where(i=>i.Blocker==null))
        {
            if (!root.GetProperty("rows").TryGetProperty(item.PlanId,out var row) || Text(row,"mc")!=item.Minecraft) continue;
            var detail=row.GetProperty("detail");
            string? key=(item.Kind,item.Case) switch {
                ("native","single")=>"单人图形", ("native","network")=>"双端", ("native","server")=>"专服",
                ("hybrid","network")=>"模组双端", ("hybrid","K15")=>"插件 K15", ("hybrid","K16")=>"插件双端",
                ("hybrid","K18" or "server")=>"双装", ("hybrid","mod-server")=>"模组重启",
                ("plugin","server")=>"K15", _=>null
            };
            string? hint = key != null && detail.TryGetProperty(key,out var value) ? value.GetString() : null;
            if (key==null && detail.TryGetProperty("专项",out var cases) && cases.GetString()!.Contains(item.Case,StringComparison.Ordinal))
                hint=cases.GetString();
            if (!string.IsNullOrEmpty(hint) && hint is not ("待测" or "未测" or "—"))
                Add(item.Id,new("coverage-hint","REVIEW_REQUIRED",[],null,null,hint));
        }
    }

    private void ImportFinal(string path, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(Bytes(path),JsonOptions);
        var root = doc.RootElement;
        Require(Text(root,"scope")=="ChatImage "+release+" K16" && Text(root,"reportType")=="consolidated",
            "须指定同一发行版的 K16 最终汇总");
        var at=root.GetProperty("completed").GetDateTimeOffset();
        string serverHash=Text(root,"bukkitSha256");
        var folder=new FileInfo(path).Directory!;
        var seen=new HashSet<string>();
        foreach(var row in root.GetProperty("rows").EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var id=Text(row,"id");
            Require(seen.Add(id) && items.ContainsKey(id),"重复或未知 K16 分项 "+id);
            var item=items[id];
            Require(item.Kind=="plugin" && item.Case=="K16" && item.Minecraft==Text(row,"minecraft") &&
                item.Server==Text(row,"server") && item.Build==Text(row,"build") && item.ClientLoader==Text(row,"loader") &&
                item.ClientBuild==Text(row,"loaderVersion") && item.Jars[1]==Text(row,"jar"),"K16 索引环境不同 "+id);
            if (Text(row,"status")=="BLOCKED") continue;
            Require(Text(row,"status")=="PASS" && Number(row,"transfers")==8 && Protocol.IsSha(serverHash) &&
                Protocol.IsSha(Text(row,"clientSha256")),"历史 K16 记录缺少成品或完整传输");
            string[] hashes=[serverHash,Text(row,"clientSha256")];
            string type="K16-"+Text(row,"source");
            try
            {
                string evidence=Text(row,"evidence");
                string sha;
                if (type=="K16-original-report")
                {
                    string key=item.PlanId+"-"+item.Client;
                    Require(evidence=="../"+key+"/audit.json","历史审计路径与组合不符");
                    var bytes=Bytes(Path.Combine(folder.Parent!.FullName,key,"audit.json"));
                    using var audit=JsonDocument.Parse(bytes,JsonOptions);
                    CheckOriginal(audit.RootElement,key,hashes);
                    sha=Protocol.Hash(bytes);
                }
                else
                {
                    string batch=Text(row,"batch");
                    Require(type is "K16-managed-v2" or "K16-matrix-v1" && Regex.IsMatch(batch,@"\A[a-f0-9]{32}\z") &&
                        Regex.IsMatch(evidence,@"\A(?:\.\./){3,4}(?:tests/\.local/k16matrix/(?:controller|local)|ChatImageTestRunner/\.local/managed/[A-Za-z0-9_-]+)/reports/matrix-"+batch+@"/receipts/[a-f0-9]{32}\.json\z"),
                        "K16 收据来源路径无效");
                    var file=new FileInfo(Path.GetFullPath(evidence,folder.FullName));
                    var report=ReadMatrix(Path.Combine(file.Directory!.Parent!.FullName,"summary.json"));
                    var old=report.Items.Single(i=>i.Id==id);
                    var result=report.Rows.Single(r=>r.Id==id);
                    sha=Text(row,"receiptSha256");
                    Require(MatrixCheckpoint.Stable(result) && result.EvidenceHash==sha && result.Evidence=="receipts/"+file.Name &&
                        result.Lease?.Batch==batch && (result.Archive!=null)==(type=="K16-managed-v2") &&
                        Protocol.Digest(old)==Protocol.Digest(item with { JarHashes=hashes,Blocker=null }),
                        "K16 收据、成品或部署不同");
                }
                Add(id,new(type,serverHash==item.JarHashes[0] ? "PASS" : "TARGET_CHANGED",hashes,sha,at));
            }
            catch (Exception e) when (e is not OutOfMemoryException and not OperationCanceledException)
            {
                // Never turn a missing archived file into an automatic rerun of a completed branch.
                Add(id,new(type,"UNVERIFIED",hashes,null,at,e.GetType().Name+"，原始证据或收据需复核"));
            }
        }
        Require(seen.Count==Number(root,"total") && items.Values.Where(i=>i.Kind=="plugin" && i.Case=="K16" && i.Blocker==null)
            .All(i=>seen.Contains(i.Id)),"K16 汇总缺少计划内分项");
    }

    internal static void CheckOriginal(JsonElement root,string key,string[] hashes)
    {
        var sessions=root.GetProperty("sessions");
        Require(Text(root,"key")==key && sessions.GetArrayLength()==2,"K16 缺少两份会话");
        HashSet<Guid> worlds=[];
        HashSet<string> publications=[];
        for (int i=0;i<2;i++)
        {
            var s=sessions[i];
            var transfers=s.GetProperty("transfers");
            var files=s.GetProperty("hashes");
            Require(Text(s,"case")==(i==0?"N05":"R01") && transfers.GetArrayLength()==(i==0?6:2) &&
                Text(s,"plugin")==hashes[0] && Text(s,"jar")==hashes[1] && Protocol.IsSha(Text(s,"driver")) &&
                Protocol.IsSha(Text(s,"core")) && Number(s,"server_exit")==0 && Flag(s,"released") &&
                Number(s,"port") is >0 and <=65535 && Guid.TryParse(Text(s,"world"),out var world) &&
                world!=Guid.Empty && worlds.Add(world) && Protocol.IsSha(Text(files,"session.json")) &&
                Protocol.IsSha(Text(files,"verified.json")),"K16 世界、成品或退出核对失败");
            foreach (string role in new[]{"A","B"})
            {
                var player=s.GetProperty("roles").GetProperty(role);
                var counts=player.GetProperty("counts");
                int handshakes=i==1 && role=="A" ? 3 : 1;
                Require(Number(player,"exits")==0 && Number(counts,"WELCOME")==handshakes &&
                    Number(counts,"HELLO")==handshakes && Number(counts,"JOINED")==handshakes &&
                    Protocol.IsSha(Text(files,$"events/{role}.jsonl")),"K16 握手或退出核对失败");
                if (handshakes==3) Require(Number(counts,"INTERRUPT_BEGIN")==2 && Number(counts,"DISCONNECTED")==2,
                    "K16 缺少两个断点");
            }
            for (int j=0;j<transfers.GetArrayLength();j++)
            {
                var tx=transfers[j];
                string a=j<3 ? "A":"B", b=j<3 ? "B":"A", hash=Text(tx,"original");
                string asset=i==1 ? "chunks.gif" : new[]{"chart.png","loop.gif","chunks.gif"}[j%3];
                int blocks=asset=="chunks.gif"?2:1;
                Require(Number(tx,"step")==j+1 && Text(tx,"asset")==asset && Text(tx,"sender")==a &&
                    Text(tx,"receiver")==b && Number(tx,"bytes")>0 && Number(tx,"up")>=blocks && Number(tx,"down")>=blocks &&
                    Protocol.IsSha(hash) && publications.Add(hash) && hash==Text(tx,"cache") &&
                    hash==Text(files,$"sources/{a}/{j+1}/source.bin") && hash==Text(files,$"cache/{b}/{j+1}.bin") &&
                    Protocol.IsSha(Text(files,$"frames/{b}/{j+1}/frames.csv")) &&
                    Number(tx,"samples") >= (asset=="chart.png"?1:asset=="loop.gif"?9:33) &&
                    (asset=="chart.png" || Number(tx,"cycles")>=2),"K16 方向、分块、缓存或播放记录不符");
            }
        }
    }
}
