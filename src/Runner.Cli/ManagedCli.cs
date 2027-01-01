using System.Diagnostics;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using Runner.Core;
using Runner.Services;
using Runner.Services.Compatibility;

internal static class ManagedCli
{
    private sealed record Submission(ManagedPlan Plan, string Catalog, string CatalogSha256,
        string? Distribution, string? ConsentProject, bool AllowServer, bool AllowNetwork, int Memory,
        bool Local, string? Listen, MatrixSettings Settings, int Timeout, MatrixBudget Budget, string? Identity = null);
    private sealed record Owner(int Pid, long Started);
    private static readonly JsonSerializerOptions Json = new(Protocol.Json) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value, Json));
    private static readonly string[] Flags = ["--extend","--allow-server","--allow-network","--no-local","--strict","--once","--retry-failed","--failed","--launch","--fresh","--auto-update","--install-startup","--offer-update","--require-remote"];
    private static readonly string[] Common = ["--data-dir","--allow-server","--allow-network","--consent-project","--memory","--max-parallel","--identity-dir","--reserve-memory","--reserve-disk","--reserve-vram","--cpu-limit","--gpu-limit","--graphics","--strategy"];
    public static bool Handles(string[] args) => args.FirstOrDefault() is "native-plan" or "catalog-import" or "discover" or "provision" or "catalog-sign" or "agent-start" or "agent-remove" or "preflight" or "submit" or "wait" or "agent" or
        "pause" or "cancel" or "diagnose" or "recover" or "nodes" or "_supervise" or "_execute" ||
        args.FirstOrDefault() == "plan" && (args.Contains("--plan") || args.Contains("--from") || args.Contains("--csv")) ||
        args.FirstOrDefault() is "verify" or "resume" or "result" && args.Contains("--ticket");

    private static void Save(string path, object value)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, Json);
            stream.Flush(true);
        }
        File.Move(temp, path, true);
    }

    private static string Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static Process Start(string command, string data, string ticket) =>
        DetachedProcess.StartCli(command, "--data-dir", data, "--ticket", ticket);

    private static bool Alive(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            var owner = Protocol.Decode<Owner>(Read(path));
            using var process = Process.GetProcessById(owner.Pid);
            return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == owner.Started;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return false; }
    }

    public static async Task<int> RunAsync(string[] args, CancellationToken ct)
    {
        try { return await ExecuteAsync(args, ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return 130; }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Print(new { status = "ERROR", error = e.Message });
            return 2;
        }
    }

    private static async Task<int> ExecuteAsync(string[] args, CancellationToken ct)
    {
        string verb = args[0];
        string[] allowed = verb switch
        {
            "discover" => ["--listen","--catalog","--plan","--data-dir","--identity-dir","--timeout","--distribution","--offer-update"],
            "provision" => ["--listen","--peer","--catalog","--plan","--data-dir","--identity-dir","--timeout"],
            "catalog-sign" => ["--catalog","--data-dir","--generation","--update-file"],
            "native-plan" => ["--plan","--csv","--manifest","--catalog","--extend","--output"],
            "catalog-import" => ["--csv","--manifest","--inventory","--plan","--output","--observer",
                "--client-lock","--runtime-catalog","--runtime-sha256","--network-bundle","--network-sha256"],
            "agent-start" or "agent-remove" => ["--data-dir"],
            "preflight" => [..Common,"--plan","--catalog","--launch","--fresh"],
            "agent" => [..Common,"--address","--name","--fingerprint","--once","--trust-catalog","--trust-publisher","--auto-update","--install-startup","--seed-dir"],
            "plan" => ["--data-dir","--plan","--catalog","--from","--output","--failed","--history","--artifacts",
                "--csv","--manifest","--k16-final"],
            "submit" => [..Common,"--plan","--catalog","--listen","--no-local","--distribution",
                "--strict","--retries","--job-timeout","--timeout","--idle-timeout","--discovery","--circuit","--require-remote"],
            "recover" => ["--data-dir"],
            "wait" => ["--ticket","--data-dir","--timeout"],
            "diagnose" => ["--ticket","--data-dir","--id"],
            "resume" => ["--ticket","--data-dir","--retry-failed"],
            _ => ["--ticket","--data-dir"]
        };
        var opts = new Dictionary<string,string>();
        var history = new List<string>();
        for (var i=1; i<args.Length; ++i)
        {
            string key = args[i];
            if (!allowed.Contains(key) || opts.ContainsKey(key)) throw new ArgumentException("未知或重复选项 " + key);
            if (!Flags.Contains(key) && (i+1 == args.Length || args[i+1].StartsWith("--")))
                throw new ArgumentException("缺少参数值 " + key);
            if (key == "--history") history.Add(args[++i]);
            else opts.Add(key, Flags.Contains(key) ? "true" : args[++i]);
        }
        string Need(string key) => opts.TryGetValue(key, out var value) ? value : throw new ArgumentException("缺少 " + key);
        bool Has(string name) => opts.ContainsKey(name);
        int Number(string key, int fallback, int min = 1, int max = 86400) =>
            !Has(key) ? fallback : int.TryParse(Need(key), out int value) && value >= min && value <= max
                ? value : throw new ArgumentException($"{key} 取值 {min}–{max}");
        string? Local(string key) => Has(key) ? Path.GetFullPath(Need(key)) : null;
        var budget = new MatrixBudget(Number("--reserve-memory",4096,0,1048576),Number("--reserve-disk",4096,0,1048576),
            Number("--reserve-vram",1024,0,1048576),Number("--cpu-limit",85,1,100),Number("--gpu-limit",80,1,100),
            Number("--graphics",1,0,8),opts.GetValueOrDefault("--strategy") ?? "balanced");
        budget.Validate();
        string dir = Local("--data-dir") ?? RunnerHost.DefaultDirectory;
        string queue = Path.Combine(dir, "managed");
        if (verb == "native-plan")
        {
            var result = NativePlan.Prepare(ManagedPlan.Read(Need("--plan")), Need("--csv"), Need("--manifest"),
                Local("--catalog"), Has("--extend"), Local("--output"), ct);
            Print(result);
            return result.Deferred.Length == 0 ? 0 : 1;
        }
        if (verb == "plan" && Has("--csv"))
        {
            if (opts.Keys.Except(["--csv","--manifest","--k16-final","--output","--data-dir","--catalog"]).Any())
                throw new ArgumentException("全表计划仅接受 --csv、--manifest、--history、--k16-final、--catalog 与 --output");
            var scope = ManagedScope.Compare(Need("--csv"),Need("--manifest"),history,Local("--k16-final"),Local("--output"),ct,Local("--catalog"));
            Print(scope);
            return scope.Counts.ContainsKey("HOLD") || scope.Counts.ContainsKey("ARTIFACT_BLOCKED") ? 1 : 0;
        }
        if (verb == "plan" && (Has("--manifest") || Has("--k16-final"))) throw new ArgumentException("必须传入 --csv");
        if (verb == "catalog-import")
        {
            var imported = ManagedCatalog.Export(new(Need("--csv"),Need("--manifest"),Need("--inventory")),
                ManagedPlan.Read(Need("--plan")),Need("--output"),ct,Local("--observer"),
                Local("--client-lock"),Local("--runtime-catalog"),opts.GetValueOrDefault("--runtime-sha256"),
                Local("--network-bundle"),opts.GetValueOrDefault("--network-sha256"));
            Print(imported);
            return imported.Missing.Count == 0 ? 0 : 1;
        }
        if (verb == "discover")
        {
            string identity = Local("--identity-dir") ?? dir;
            if (!File.Exists(Path.Combine(identity,"network","controller.bin")))
            {
                Print(new {status="NO_CONTROLLER_IDENTITY", paired=0, online=0, ready=0});
                return 1;
            }
            var inventory = MatrixRuntime.Open(ManagedPlan.Read(Need("--plan")), Need("--catalog"),ct,Local("--distribution"));
            await using var leader = new RunnerHost(dir,true,true,false,identity);
            leader.SetDiscovery(inventory,Has("--offer-update"));
            await leader.ListenAsync(Need("--listen"));
            var result = await leader.DiscoverAsync(TimeSpan.FromSeconds(Number("--timeout",90,1,3600)),ct);
            Save(Path.Combine(dir,"discovery-missing.json"),leader.DiscoveryMissing());
            Save(Path.Combine(dir,"discovery.json"),result);
            Print(result);
            return result.Ready == 0 ? 1 : 0;
        }
        if (verb == "provision")
        {
            var peer = IPAddress.Parse(Need("--peer"));
            var inventory = MatrixRuntime.Open(ManagedPlan.Read(Need("--plan")),Need("--catalog"),ct);
            await using var leader = new RunnerHost(dir,true,true,false,Local("--identity-dir"));
            leader.SetInventory(inventory);
            await leader.ListenAsync(Need("--listen"),peer);
            using var binary = File.OpenRead(Environment.ProcessPath!);
            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(binary));
            Print(new { url=leader.Address+"/v1/install/"+sha+"/Runner.Cli.exe", sha256=sha, leader.PublicKeyPin,
                leader.Fingerprint, catalog=Protocol.Hash(File.ReadAllBytes(Need("--catalog"))) });
            var missing = await leader.AuditResult.WaitAsync(TimeSpan.FromSeconds(Number("--timeout",600)),ct);
            var path = Path.Combine(dir,"missing.json");
            Save(path,missing);
            Print(new { missing=missing.Length,path });
            await Task.Delay(1000,ct);
            return 0;
        }
        if (verb == "catalog-sign")
        {
            string publisher = CatalogTrust.Approve(dir,Path.GetFullPath(Need("--catalog")),Local("--update-file"),
                long.Parse(Need("--generation")));
            Print(new { publisher });
            return 0;
        }
        string profile = Path.Combine(dir,"agent.json");
        const string startup = @"Software\Microsoft\Windows\CurrentVersion\Run";
        string registration = "ChatImageWorker-" + Protocol.Digest(dir)[..12];
        if (verb == "agent-remove")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(startup,true);
            key?.DeleteValue(registration,false);
            File.Delete(profile);
            Print(new { status="REMOVED" });
            return 0;
        }
        if (verb == "agent-start")
        {
            var saved = Protocol.Decode<string[]>(Read(profile));
            if (saved.Any(k => k is "--install-startup" or "--address" or "--data-dir" or "--once"))
                throw new InvalidDataException("本机启动配置无效");
            return await ExecuteAsync(["agent","--data-dir",dir,..saved],ct);
        }
        if (verb == "preflight")
        {
            var matrix = MatrixRuntime.Open(ManagedPlan.Read(Need("--plan")),Need("--catalog"),ct);
            await using var localHost = new RunnerHost(dir,true,true,false) { Budget=budget, AllowServer=Has("--allow-server"),
                AllowNetwork=Has("--allow-network"),MemoryLimitMb=Number("--memory",8192,1024,65536) };
            if (Local("--consent-project") is { } path) localHost.UseProjectConsent(path);
            var rows = await matrix.PreflightAsync(localHost,Has("--launch"),Has("--fresh"),ct);
            Print(new { items=rows });
            return rows.Any(r => r.Blocker != null) ? 1 : 0;
        }
        if (verb == "agent")
        {
            bool publisher = Has("--trust-publisher");
            string trust = Need(publisher ? "--trust-publisher" : "--trust-catalog");
            if (publisher && Has("--trust-catalog") || !Protocol.IsSha(trust) || Has("--auto-update") && !publisher ||
                Has("--once") && Has("--install-startup")) throw new ArgumentException("无效的信任、更新或启动设置");
            if (Local("--identity-dir") is { } paired && (Has("--address") || !File.Exists(Path.Combine(paired,"network","worker.bin"))))
                throw new InvalidOperationException("指定的已有配对目录未配对或请求了重新配对");
            await using var worker = new RunnerHost(dir, false, true, false,Local("--identity-dir")) {
                ResourceRoots = (opts.GetValueOrDefault("--seed-dir") ?? "").Split(';',StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => Path.GetFullPath(p)).ToArray(), Budget=budget, AllowServer = Has("--allow-server"),
                AllowNetwork = Has("--allow-network"), MemoryLimitMb = Number("--memory", 8192, 1024, 65536) };
            if (Local("--consent-project") is { } local) worker.UseProjectConsent(local);
            if (Has("--address"))
            {
                var pairingCode = await Console.In.ReadLineAsync(ct) ?? throw new ArgumentException("需要从标准输入提供一次性配对码");
                await worker.PairAsync(Need("--address"),Need("--fingerprint"),pairingCode,opts.GetValueOrDefault("--name") ?? Environment.MachineName);
            }
            if (Has("--install-startup"))
            {
                if (!OperatingSystem.IsWindows() || !worker.IsPaired || Environment.ProcessPath is not { } exe ||
                    Path.GetFileName(exe) != "Runner.Cli.exe") throw new InvalidOperationException("需要已配对的 Windows CLI");
                var config = opts.Where(o => o.Key is not ("--name" or "--address" or "--fingerprint" or "--data-dir" or "--install-startup"))
                    .SelectMany(p => Flags.Contains(p.Key) ? new[]{p.Key} :
                        [p.Key,p.Key is "--consent-project" or "--identity-dir" ? Path.GetFullPath(p.Value) : p.Key == "--seed-dir" ? string.Join(';',worker.ResourceRoots) : p.Value]).ToArray();
                Save(profile,config);
                using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(startup);
                key.SetValue(registration,$"\"{exe}\" agent-start --data-dir \"{dir}\"");
                Print(new { status="INSTALLED",profile });
                return 0;
            }
            await worker.RunManagedWorkerAsync(trust,Number("--max-parallel",8,1,256),Has("--once"),ct,publisher,Has("--auto-update"));
            return 0;
        }
        if ((history.Count != 0 || Has("--artifacts")) &&
            (history.Count == 0 || !Has("--artifacts") || !Has("--from") || Has("--plan") || Has("--failed") || Has("--catalog")))
            throw new ArgumentException("--history 和 --artifacts 仅与 --from <K16 队列> 及可选的 --output 一起使用");
        if (verb == "plan" && Has("--from"))
        {
            var comparison = history.Count == 0 ? null : K16History.Compare(Need("--from"), Need("--artifacts"), history);
            var plan = comparison != null ? comparison.Plan : Import(Need("--from"),Has("--failed"),dir,Local("--catalog"),ct);
            if (plan == null)
            {
                if (comparison == null) Print(new {status="NO_CHANGES",count=0});
                else Print(new {status="NO_CHANGES",count=0,comparison.Decisions});
                return 0;
            }
            if (Local("--output") is not { } path) Print(plan);
            else
            {
                using var stream = File.Open(path,FileMode.CreateNew,FileAccess.Write);
                JsonSerializer.Serialize(stream,plan,Json);
                if (comparison == null) Print(new { path, count = plan.Items.Length });
                else Print(new { path, count = plan.Items.Length, comparison.Decisions });
            }
            return 0;
        }
        if (verb == "recover")
        {
            if (Directory.Exists(queue))
                foreach (var folder in Directory.EnumerateDirectories(queue))
                {
                    if (!File.Exists(Path.Combine(folder,"submission.json")) || File.Exists(Path.Combine(folder,"completed.json")) ||
                        Alive(Path.Combine(folder,"owner.json"))) continue;
                    return await ExecuteAsync(["resume","--data-dir",dir,"--ticket",Path.GetFileName(folder)],ct);
                }
            Print(new { status="IDLE" });
            return 0;
        }
        string ticket = verb is "submit" or "plan" ? Guid.NewGuid().ToString("N") : Need("--ticket");
        if (!Guid.TryParseExact(ticket,"N",out var guid) || guid.ToString("N") != ticket)
            throw new ArgumentException("无效提交编号");
        string pathRoot = Path.Combine(queue, ticket);
        string FileAt(string name) => Path.Combine(pathRoot,name);
        string submission = FileAt("submission.json"), completed = FileAt("completed.json"), owner = FileAt("owner.json"),
            control = FileAt("control.json"), retry = FileAt("retry"), job = FileAt("controller.json");
        string report = Path.Combine(dir,"reports","matrix-"+ticket);
        string summary = Path.Combine(report,"summary.json"), ai = Path.Combine(report,"ai.json");
        string? Signal() => File.Exists(control) ? Protocol.Decode<string>(Read(control)) : null;
        bool Running() => Alive(owner) || Alive(job);
        int timeout = Number("--timeout",0,1,4294967);
        if (verb is "plan" or "submit")
        {
            var plan = ManagedPlan.Read(Need("--plan"));
            string catalog = Path.GetFullPath(Need("--catalog"));
            var settings = new MatrixSettings(Number("--max-parallel",8,1,256),Number("--retries",1,0,10),
                Number("--discovery",45), Number("--job-timeout",3600), Number("--idle-timeout",300),
                Has("--strict"),Number("--circuit",3,1,100),budget.Strategy,Has("--require-remote"));
            string? listen = opts.GetValueOrDefault("--listen");
            if (Has("--no-local") && listen == null) throw new ArgumentException("--no-local 需要 --listen");
            if (settings.RequireRemote && (listen == null ||
                !File.Exists(Path.Combine(Local("--identity-dir") ?? dir,"network","controller.bin"))))
                throw new ArgumentException("--require-remote 需要 --listen 和已配置的主节点身份");
            var runtime = MatrixRuntime.Open(plan,catalog,ct,Local("--distribution"));
            if (verb == "plan")
            {
                Print(new { plan.Name, items=runtime.Plan.Items.Select(i => new {i.Id,i.Minecraft,i.Build,i.ClientLoader,
                    i.ClientBuild,i.JarHashes, blocker=i.Blocker ?? runtime.Missing.GetValueOrDefault(i.Id) }),
                    stage="INVENTORY_ONLY", runtime.ProfileHash });
                return 0;
            }
            if (settings.Strict && runtime.Missing.Count != 0)
            {
                Print(new {status="BLOCKED",stage="INVENTORY_ONLY",runtime.Missing});
                return 1;
            }
            Directory.CreateDirectory(pathRoot);
            var config = new Submission(plan,catalog,Protocol.Hash(File.ReadAllBytes(catalog)),Local("--distribution"),
                Local("--consent-project"),Has("--allow-server"),Has("--allow-network"),Number("--memory",8192,1024,65536),
                !Has("--no-local"),listen,settings,timeout,budget,Local("--identity-dir"));
            Save(submission,config);
        }
        if (!File.Exists(submission)) throw new ArgumentException("此数据目录没有该提交");
        if (verb is "submit" or "resume")
        {
            using var startLock = File.Open(FileAt("start.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
            if (Running() && !File.Exists(completed)) throw new InvalidOperationException("此批次已经运行");
            if (Has("--retry-failed")) File.WriteAllText(retry,"1");
            File.Delete(completed);
            File.Delete(control);
            using var process = Start("_supervise",dir,ticket);
            Save(owner,new Owner(process.Id,process.StartTime.ToUniversalTime().Ticks));
            Print(new { ticket, status="SUBMITTED", completion=completed });
            return 0;
        }
        if (verb is "_supervise" or "_execute")
        {
            using var output = new StreamWriter(FileAt(verb+".log"),true) { AutoFlush=true };
            Console.SetError(output);
            Console.SetOut(output);
            if (verb == "_supervise")
            {
                for (int i=0; i<3; ++i)
                {
                    using var child = Start("_execute",dir,ticket);
                    Save(job,new Owner(child.Id,child.StartTime.ToUniversalTime().Ticks));
                    await child.WaitForExitAsync(ct);
                    if (File.Exists(completed)) return child.ExitCode;
                    if (Signal() != null || child.ExitCode==2) break;
                    await Task.Delay(1000*(i+1),ct);
                }
                Interrupt();
                return 2;
            }
            try
            {
                var config = Protocol.Decode<Submission>(Read(submission));
                if (Protocol.Hash(File.ReadAllBytes(config.Catalog)) != config.CatalogSha256)
                    throw new InvalidDataException("资源目录已变化，请新建增量计划");
                bool loopback = config.Listen != null && Uri.TryCreate(config.Listen,UriKind.Absolute,out var endpoint) &&
                    IPAddress.TryParse(endpoint.Host,out var ip) && IPAddress.IsLoopback(ip);
                var runtime = MatrixRuntime.Open(config.Plan, config.Catalog,ct,config.Distribution,loopback,ticket);
                MatrixResult result;
                await using (var host = new RunnerHost(dir,config.Local,true,false,config.Identity) {
                    Budget=config.Budget, AllowNetwork=config.AllowNetwork, AllowServer=config.AllowServer, MemoryLimitMb=config.Memory })
                {
                    if (config.ConsentProject != null) host.UseProjectConsent(config.ConsentProject);
                    if (config.Listen != null) await host.ListenAsync(config.Listen);
                    bool retryFailed = File.Exists(retry);
                    File.Delete(retry);
                    result = await host.RunMatrixAsync(runtime,config.Settings,ticket,retryFailed,ct,
                        config.Timeout == 0 ? null : TimeSpan.FromSeconds(config.Timeout),control:Signal);
                }
                MatrixResult.Read(dir,ticket,true);
                var replayed = await runtime.ReplayAsync(dir,result,ct);
                Save(completed,new { ticket, result.Status, result.ExitCode, replayed, report=ai, at=DateTimeOffset.UtcNow });
                return result.ExitCode;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                output.WriteLine(ex);
                Interrupt(ex.Message);
                return 2;
            }
        }
        void Interrupt(string? error = null)
        {
            var strict = Protocol.Decode<Submission>(Read(submission)).Settings.Strict;
            var status = Signal() ?? (strict && error != null ? "PAUSED" : "INTERRUPTED");
            if (File.Exists(summary))
            {
                try { MatrixResult.MarkInterrupted(dir,ticket,status,error); }
                catch (Exception e) when (e is IOException or JsonException or InvalidDataException)
                { error = $"{error} {e.Message}"; }
            }
            Save(completed,new { ticket,status,exitCode=2,category="INFRASTRUCTURE_FAILURE",
                error=error ?? "控制进程已退出",log=FileAt("_execute.log") });
        }
        if (verb is "pause" or "cancel")
        {
            if (!File.Exists(completed)) Save(control,verb=="pause" ? "PAUSED":"CANCELLED");
        }
        if (verb == "nodes")
        {
            var file = Path.Combine(report,"nodes.json");
            if (File.Exists(file)) Console.WriteLine(Read(file));
            else Print(new { ticket, nodes=Array.Empty<object>() });
            return 0;
        }
        if (verb is "pause" or "cancel" or "wait")
        {
            using var changed = new FileSystemWatcher(pathRoot, "completed.json");
            var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            changed.Renamed += (_,_) => wake.TrySetResult();
            changed.Created += (_,_) => wake.TrySetResult();
            changed.EnableRaisingEvents = true;
            var started = Stopwatch.StartNew();
            while (!File.Exists(completed))
            {
                if (!Running()) { Interrupt(); break; }
                if (timeout > 0 && started.Elapsed.TotalSeconds >= timeout)
                { Print(new {ticket,status="WAIT_TIMEOUT"}); return 1; }
                await Task.WhenAny(wake.Task,Task.Delay(1000,ct));
                ct.ThrowIfCancellationRequested();
            }
        }
        if (!File.Exists(completed) && !Running()) Interrupt();
        if (verb == "diagnose")
        {
            var row = MatrixResult.Read(dir,ticket).Rows.Single(r=>r.Id==Need("--id"));
            var details = row.Lease is { } lease && row.Diagnostic == "diagnostics/"+lease.Challenge+".txt"
                ? Read(Path.Combine(report,row.Diagnostic)) : null;
            Print(new { row,details });
            return 0;
        }
        if (!File.Exists(completed)) { Print(new { ticket,status="RUNNING" }); return 1; }
        using var doc = JsonDocument.Parse(Read(completed));
        int code = doc.RootElement.GetProperty("exitCode").GetInt32();
        if (verb=="verify" && code!=2)
        {
            var verified=MatrixResult.Read(dir,ticket,true);
            var config = Protocol.Decode<Submission>(Read(submission));
            if (Protocol.Hash(File.ReadAllBytes(config.Catalog)) != config.CatalogSha256)
                throw new InvalidDataException("复核时环境目录摘要变化");
            var matrix = MatrixRuntime.Open(config.Plan,config.Catalog,ct,replayOnly:true);
            var replayed = await matrix.ReplayAsync(dir,verified,ct);
            Print(new {ticket,verified.Status,verified.Counts,evidenceVerified=true,replayed});
            return verified.ExitCode;
        }
        Console.WriteLine(Read(verb=="result" && code!=2 ? ai : completed));
        return code;
    }

    private static ManagedPlan? Import(string source, bool failed, string data, string? catalog, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(source),new() { AllowDuplicateProperties=false });
        var root = doc.RootElement;
        var items = new HashSet<string>();
        void Add(JsonElement row)
        {
            if (row.ValueKind==JsonValueKind.String) { items.Add(row.GetString()!); return; }
            var status = row.TryGetProperty("status",out var value) ? value.GetString() : null;
            if (status=="PASS" && (!row.TryGetProperty("unstable",out var unstable) || !unstable.GetBoolean()) ||
                failed && status is not ("FAIL" or "PARTIAL" or "TIMEOUT" or "PASS")) return;
            string id = row.GetProperty("id").GetString()!;
            if (!id.Contains('.') && row.TryGetProperty("client",out var client) && client.ValueKind==JsonValueKind.String)
                id+=".K16."+client.GetString();
            items.Add(id);
        }
        string? reuse = null;
        if (root.ValueKind==JsonValueKind.Array) foreach (var r in root.EnumerateArray()) Add(r);
        else if (root.TryGetProperty("tasks",out var tasks))
            foreach (var task in tasks.EnumerateArray())
                foreach (var r in task.GetProperty("items").EnumerateArray()) Add(r);
        else
        {
            if (root.TryGetProperty("batch",out var batch) || root.TryGetProperty("scope", out var scope) &&
                scope.GetString() is "matrix" or "server-only")
            {
                if (batch.ValueKind != JsonValueKind.String || !Guid.TryParseExact(batch.GetString(),"N",out var id))
                    throw new InvalidDataException("矩阵批次编号缺失或无效");
                var file = new FileInfo(source);
                string name = id.ToString("N");
                if (file.Name == "summary.json" && file.Directory?.Parent?.Name == "reports" &&
                    file.Directory.Name == "matrix-" + name && file.Directory.Parent.Parent is { } origin)
                {
                    if (!File.Exists(Path.Combine(origin.FullName, "managed", name, "submission.json")))
                    {
                        var checkpoint = MatrixCheckpoint.FromSummary(source);
                        var runtime = catalog == null || failed ? null : MatrixRuntime.Open(
                            new(2,"compare",checkpoint.Rows.Select(r => r.Id).ToArray()),catalog,ct);
                        return checkpoint.Remaining(failed, runtime);
                    }
                    if (file.FullName.Equals(Path.Combine(data,"reports","matrix-"+name,"summary.json"),StringComparison.OrdinalIgnoreCase))
                        reuse=name;
                }
                else throw new InvalidDataException("矩阵选择须使用原始报告路径复核流水与收据");
            }
            foreach (var r in root.GetProperty("rows").EnumerateArray()) Add(r);
        }
        if (reuse != null && !failed && catalog != null)
        {
            var previous = MatrixResult.Read(data,reuse,true);
            var scope = new ManagedPlan(2,"compare",previous.Rows.Select(r=>r.Id).ToArray());
            var current = MatrixRuntime.Open(scope,catalog,ct);
            foreach (var row in previous.Rows.Where(r=>!current.CanReuse(r))) items.Add(row.Id);
        }
        if (items.Count==0) return null;
        return new(2,failed?"retry":"remaining",items.ToArray(),ReuseBatch:reuse);
    }
}
