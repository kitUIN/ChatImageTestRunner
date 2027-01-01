using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using Runner.Reporting;
using Runner.Controller;
using Runner.Services;
using Runner.Services.Compatibility;
using Runner.Services.Suites;
using Runner.Storage;

if (OfflineUpdate.TryRunHelper(args, out var helperCode)) return helperCode;
Console.OutputEncoding = Encoding.UTF8;
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value, json));
var options = new Dictionary<string, string>(StringComparer.Ordinal);
string? Opt(string key) => options.GetValueOrDefault(key);
string Required(string key) => Opt(key) ?? throw new ArgumentException($"缺少 {key}");
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var verb = args.FirstOrDefault() ?? "help";
bool baseline = verb is "baseline-config" or "baseline-node" or "baseline" or "_baseline" or "_baseline-worker"
    || (verb is "wait" or "cancel" && args.Contains("--run"));
try
{
    if (!baseline && ManagedCli.Handles(args)) return await ManagedCli.RunAsync(args, stop.Token);
    if (verb is "help" or "--help" or "-h")
    {
        Console.WriteLine("""
            ChatImage Test Runner · Minecraft compatibility
            native-plan --plan <v2.json> --csv <matrix.csv> --manifest <builds.json> [--extend] [--catalog <catalog.json>] [--output <new.json>]
            plan --plan <v2.json> --catalog <catalog.json> | plan --from <report> [--failed] [--output <file>]
            plan --csv <matrix.csv> --manifest <release.json> [--history <summary.json> ...] [--k16-final <summary.json>] [--catalog <catalog.json>] [--output <v2.json>]
            plan --from <remaining-clients.json> --history <summary.json> [--history ...] --artifacts <pins.json> [--output <file>]
            preflight --plan <v2.json> --catalog <catalog.json> [--launch] [--fresh] [node options]
            catalog-import --csv <csv> --manifest <release.json> --inventory <inventory.json> --plan <v2.json> --output <new-dir>
                [--observer <HyObserver.jar>] [--client-lock <matrix-drivers.json> --runtime-catalog <catalog.json> --runtime-sha256 <hash>]
                [--network-bundle <network.json> --network-sha256 <hash>]
            discover --plan <v2.json> --catalog <catalog.json> --listen <url> [--identity-dir <dir>] [--timeout N] [--distribution <file>] [--offer-update]
            submit --plan <v2.json> --catalog <catalog.json> [--listen <url> --require-remote] [--strict] [--circuit N] [--strategy balanced|fifo|pipeline] [node options]
            wait | result | verify | nodes | pause | cancel | resume | diagnose --ticket <id> [--id <item>]
            recover --data-dir <directory>
            agent --trust-catalog <sha> | --trust-publisher <sha> [--auto-update] [--install-startup] [node options]
            agent-start | agent-remove --data-dir <directory>
            provision --peer <IP> --listen <https://ip:port> --catalog <catalog.json> --plan <v2.json>
            Paired identities: --identity-dir <existing directory>. Local cache discovery: agent --seed-dir <dir;dir>
            LAN resource allowlist: submit --distribution <approved digests file>
            catalog-sign --catalog <catalog.json> --generation N [--update-file <Runner.Cli.exe>]
            See docs/UNATTENDED.md for deployment, distribution policy, budgets and signals.
            matrix --project <ChatImage> --manifest <builds.json> [--csv <plan.csv>] [--inventory <inventory.json>]
                [--drivers <registry.json>] [--ids V09,P11] [--server-only] [--preview]
                [--listen <https://ip:port> [--no-local]] [--resume auto|<batch> [--retry-failed]]
                [--max-parallel N] [--retries N] [--discovery seconds] [--job-timeout seconds] [--timeout seconds]
            matrix-worker --project <ChatImage> --manifest <builds.json> [--csv <plan.csv>] [--inventory <inventory.json>]
                [--drivers <registry.json>] [--ids V09,P11] [--address <https://ip:port> --fingerprint <sha256> --name <name>]
                [--max-parallel N] [--once]
            matrix-result --batch <batch> [--verify [--checkpoint]]
            Matrix execution options on each node: --memory MB --allow-server --allow-network --consent-project <ChatImage>
            template [--schema] [--output <new-file.json>]
            baseline-config --project <ChatImage> [--build] [--timeout seconds] [--memory MB]
                [--allow-server] [--allow-network] [--consent-project <ChatImage>] [--listen <url> [--no-local]]
                [--identity-dir <controller> --prefer-node <deviceId> --publisher-dir <publisher> [--work-conserving]]
            baseline-node [--timeout seconds]
            baseline --plan <v1-check.json> [--preview | --detach]
            wait --run <runId> [--timeout seconds] | cancel --run <runId>
            run --plan <plan.json> [--preview] [--project <ChatImage>] [--build]
                [--manifest <builds.json>] [--inventory <inventory.json>] [--drivers <registry.json>] [--csv <compat.csv>] [--max-parallel N]
                [--timeout seconds] [--memory MB] [--allow-server] [--allow-network] [--consent-project <ChatImage>]
                [--listen <https://ip:port> [--no-local]] (paired workers only)
            result --run <runId>
            plan [--mode fast|full|release] [--cases boot,world] [--changed paths.txt | --affected --project <ChatImage> --base HEAD]
            check --project <ChatImage> [--build] [--mode fast|full|release] [--cases boot,world] [--changed paths.txt]
            resume --batch <id> | retry --job <id> | export --output <directory>
            build --project <ChatImage> [--build]
            inspect --manifest <builds.json> [--target <loader-version>]
            compat --project <ChatImage> --manifest <builds.json> --inventory <inventory.json> [--plan <csv>]
                [--ids V09,V35,L11,V33A] [--max-parallel N] [--timeout seconds] [--resume <id> [--retry-failed]]
                --preview | --allow-server [--consent-project <ChatImage>]
            server-check --manifest <builds.json> --target <loader-version> --runtime <installation> --java-home <jdk>
                --loader-version <version> [--minecraft <version>] [--arclight [--with-plugin]] --allow-server
            update --file <local.exe> --sha256 <trusted-hash> | rollback
            eula [--accept | --revoke]
            To run servers use --allow-server and/or --allow-network --memory 8192
            A pre-existing local opt-in can be selected with --consent-project <ChatImage>.
            boot --project <ChatImage> [--listen https://127.0.0.1:8443] [--no-local] [--timeout seconds]
            serve --listen <https://ip:port> [--no-local]
            worker [--address <https://ip:port> --fingerprint <sha256> --name <name>] [--memory MB] [--once]
            status
            verify --job <id> | verify --batch <id>
            All commands accept --data-dir <path>. New workers read the pairing code from stdin.
            """);
        return 0;
    }
    if (!baseline && verb is not ("matrix" or "matrix-worker" or "matrix-result" or "template" or "run" or "result" or "plan" or "check" or "boot" or "serve" or "worker" or "status" or "verify" or "build"
        or "update" or "rollback" or "eula" or "export" or "resume" or "retry" or "inspect" or "server-check" or "compat"))
        throw new ArgumentException("未知命令");
    for (int i = 1; i < args.Length; i++)
    {
        string key = args[i];
        bool execution = verb is "run" or "check" or "boot" or "serve" or "worker" or "resume" or "retry" or "matrix" or "matrix-worker";
        bool runtime = execution && key is ("--memory" or "--allow-server" or "--allow-network" or "--consent-project");
        if (verb is ("matrix" or "matrix-worker") && key is ("--project" or "--csv" or "--manifest" or "--inventory"
            or "--drivers" or "--ids" or "--max-parallel" or "--server-only" or "--preview")) runtime = true;
        if (verb is ("matrix" or "run") && key is ("--retries" or "--discovery" or "--job-timeout" or "--idle-timeout")) runtime = true;
        if (verb is ("plan" or "check") && key is ("--affected" or "--base" or "--project")) runtime = true;
        if (key != "--data-dir" && !runtime && !(verb switch
        {
            "baseline-config" => key is "--project" or "--build" or "--timeout" or "--memory" or "--allow-server"
                or "--allow-network" or "--consent-project" or "--listen" or "--no-local"
                or "--prefer-node" or "--identity-dir" or "--publisher-dir" or "--work-conserving",
            "baseline-node" => key == "--timeout",
            "baseline" => key is "--plan" or "--preview" or "--detach",
            "wait" => key is "--run" or "--timeout",
            "cancel" or "_baseline" or "_baseline-worker" => key == "--run",
            "template" => key is "--schema" or "--output",
            "matrix" => key is "--listen" or "--no-local" or "--resume" or "--retry-failed" or "--timeout",
            "matrix-worker" => key is "--address" or "--fingerprint" or "--name" or "--once",
            "matrix-result" => key is "--batch" or "--verify" or "--checkpoint",
            "run" => key is "--plan" or "--preview" or "--project" or "--build" or "--manifest" or "--inventory"
                or "--csv" or "--max-parallel" or "--timeout" or "--listen" or "--no-local" or "--drivers",
            "result" => key == "--run",
            "plan" => key is "--mode" or "--cases" or "--changed",
            "check" => key is "--mode" or "--cases" or "--changed" or "--project" or "--listen" or "--no-local" or "--timeout" or "--build",
            "retry" => key is "--job" or "--no-local" or "--listen" or "--timeout",
            "resume" => key is "--batch" or "--no-local" or "--listen" or "--timeout",
            "build" => key is "--project" or "--build",
            "inspect" => key is "--manifest" or "--target",
            "compat" => key is "--project" or "--manifest" or "--inventory" or "--plan" or "--ids" or "--max-parallel"
                or "--timeout" or "--resume" or "--retry-failed" or "--preview" or "--allow-server" or "--consent-project",
            "server-check" => key is "--manifest" or "--target" or "--runtime" or "--java-home" or "--minecraft"
                or "--loader-version" or "--allow-server" or "--consent-project" or "--arclight" or "--with-plugin",
            "update" => key is "--file" or "--sha256",
            "export" => key == "--output",
            "eula" => key is "--accept" or "--revoke",
            "boot" => key is "--project" or "--listen" or "--no-local" or "--timeout",
            "serve" => key is "--listen" or "--no-local",
            "verify" => key is "--job" or "--batch",
            "worker" => key is "--address" or "--fingerprint" or "--name" or "--memory" or "--once",
            _ => false
        })) throw new ArgumentException($"未知选项 {key}");
        bool flag = key is "--detach" or "--verify" or "--checkpoint" or "--server-only" or "--no-local" or "--once" or "--build" or "--allow-server" or "--allow-network" or "--accept"
            or "--revoke" or "--affected" or "--arclight" or "--with-plugin" or "--preview" or "--retry-failed" or "--schema" or "--work-conserving";
        if (!flag && (i + 1 == args.Length || args[i+1].StartsWith("--")))
            throw new ArgumentException($"缺少 {key} 的值");
        options.Add(key, flag ? "true" : args[++i]);
    }
    var dir = Path.GetFullPath(Opt("--data-dir") ?? RunnerHost.DefaultDirectory);
    MatrixSettings Settings() => new(int.Parse(Opt("--max-parallel") ?? "8"), int.Parse(Opt("--retries") ?? "1"),
        int.Parse(Opt("--discovery") ?? "45"), int.Parse(Opt("--job-timeout") ?? "3600"), int.Parse(Opt("--idle-timeout") ?? "300"));
    TimeSpan? ReadTimeout()
    {
        if (Opt("--timeout") is not { } value) return null;
        if (!int.TryParse(value, out var limit) || limit is < 1 or > 4294967)
            throw new ArgumentException("--timeout 必须为有效的正整数秒数");
        return TimeSpan.FromSeconds(limit);
    }
    if (baseline)
        return await BaselineCli.RunAsync(verb, dir, options, ReadTimeout(), stop.Token);
    async Task PairWorker(RunnerHost node)
    {
        if (node.IsPaired && Opt("--address") == null) return;
        var address = Required("--address");
        var pin = Required("--fingerprint");
        Console.Error.WriteLine("请输入主节点的一次性配对码");
        var code = await Console.In.ReadLineAsync(stop.Token) ?? throw new ArgumentException("缺少配对码");
        await node.PairAsync(address, pin, code, Opt("--name") ?? Environment.MachineName);
    }
    if (verb == "matrix-result")
    {
        if (Opt("--checkpoint") != null)
        {
            if (Opt("--verify") == null) throw new ArgumentException("--checkpoint 需指定 --verify");
            var checkpoint = MatrixCheckpoint.Read(dir, Required("--batch"));
            Print(checkpoint);
            return checkpoint.Rows.Any(r => r.Status == "UNVERIFIED") ? 2 : 0;
        }
        var saved = MatrixResult.Read(dir, Required("--batch"), Opt("--verify") != null);
        Print(saved);
        return saved.ExitCode;
    }
    if (verb is "matrix" or "matrix-worker")
    {
        var settings = Settings();
        settings.Validate();
        var timeout = ReadTimeout();
        string? resume = Opt("--resume");
        bool retry = Opt("--retry-failed") != null;
        if (retry && resume == null || resume != null && Opt("--preview") != null)
            throw new ArgumentException("重试需指定矩阵批次，预览不能续跑");
        var csv = Opt("--csv") ?? Path.Combine(Required("--project"), "docs", "ChatImage-Compatibility-Plan.csv");
        var runtime = new MatrixRuntime(new(csv, Required("--manifest"), Opt("--inventory"), Opt("--drivers"), Opt("--project")),
            Opt("--ids"), Opt("--server-only") != null, stop.Token);
        if (Opt("--preview") != null)
        {
            Print(new { runtime.Plan.PlanHash, runtime.Plan.ManifestHash, runtime.ProfileHash,
                selected = runtime.Plan.Items.Select(i => i.PlanId).Distinct().Count(), total = runtime.Plan.Items.Length,
                staticBlocked = runtime.Plan.Items.Count(i => i.Blocker != null), localReady = runtime.Ready,
                localMissing = runtime.Missing, runtime.Plan.Items });
            return 0;
        }
        await using var node = new RunnerHost(dir, verb == "matrix" && Opt("--no-local") == null, deferController: true, loadHistory: false)
        {
            AllowServer = Opt("--allow-server") != null, AllowNetwork = Opt("--allow-network") != null,
            MemoryLimitMb = int.Parse(Opt("--memory") ?? "8192")
        };
        if (Opt("--consent-project") is { } project) node.UseProjectConsent(project);
        if (verb == "matrix-worker")
        {
            await PairWorker(node);
            Console.Error.WriteLine($"矩阵节点就绪，可用分项 {runtime.Ready}/{runtime.Plan.Items.Length}");
            await node.RunMatrixWorkerAsync(runtime, settings.MaxParallel, Opt("--once") != null, stop.Token);
            return stop.IsCancellationRequested ? 130 : 0;
        }
        if (Opt("--listen") is { } address) await node.ListenAsync(address);
        var result = await node.RunMatrixAsync(runtime, settings, resume, retry, stop.Token, timeout);
        Print(result);
        return result.ExitCode;
    }
    if (verb == "template")
    {
        var text = Opt("--schema") != null ? SuitePlan.Schema : SuitePlan.Template;
        if (Opt("--output") is { } file)
        {
            using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
            stream.Write(Encoding.UTF8.GetBytes(text + Environment.NewLine));
            Print(new { path = Path.GetFullPath(file) });
        }
        else Console.WriteLine(text);
        return 0;
    }
    if (verb == "result")
    {
        var saved = SuiteResult.Read(dir, Required("--run"));
        Console.WriteLine(saved.ToJson());
        return saved.ExitCode;
    }
    if (verb == "run")
    {
        var suite = SuiteRun.Load(Required("--plan"), new SuiteInputs(Opt("--project"), Opt("--manifest"),
            Opt("--inventory"), Opt("--csv"), Opt("--build") != null, int.Parse(Opt("--max-parallel") ?? "8"),
            Opt("--drivers"), Settings()), stop.Token);
        var timeout = ReadTimeout();
        if (Opt("--preview") != null)
        {
            Print(new { version = 1, suite.Name, suite.PlanSha256, suite.Tasks });
            return 0;
        }
        if (suite.NeedsController && Opt("--no-local") != null && Opt("--listen") == null)
            throw new ArgumentException("关闭本机游戏执行时请用 --listen 启用已配对的 Worker");
        // Do not restore unrelated jobs or rewrite historical reports on a file submission.
        await using var controller = new RunnerHost(dir, Opt("--no-local") == null, deferController: true, loadHistory: false)
        {
            AllowServer = Opt("--allow-server") != null, AllowNetwork = Opt("--allow-network") != null,
            MemoryLimitMb = int.Parse(Opt("--memory") ?? "4096")
        };
        if (Opt("--consent-project") is { } project) controller.UseProjectConsent(project);
        if (suite.NeedsController && Opt("--listen") is { } address) await controller.ListenAsync(address);
        var completed = await suite.RunAsync(controller, stop.Token, new ConsoleProgress(), timeout);
        Console.WriteLine(completed.ToJson());
        return completed.ExitCode;
    }
    if (verb == "compat")
    {
        int maximum = int.Parse(Opt("--max-parallel") ?? "8");
        int window = int.Parse(Opt("--timeout") ?? "9000");
        bool preview = Opt("--preview") != null, retry = Opt("--retry-failed") != null;
        if (maximum <= 0 || window <= 0 || retry && Opt("--resume") == null || preview && Opt("--resume") != null)
            throw new ArgumentException("需要正数并行上限和运行窗口，--resume 仅用于执行，--retry-failed 需指定原批次");
        var csv = Opt("--plan") ?? Path.Combine(Required("--project"), "docs", "ChatImage-Compatibility-Plan.csv");
        var plan = CompatPlan.Load(csv, Required("--manifest"), Required("--inventory"), Opt("--ids"), stop.Token);
        if (preview)
        {
            var (resources, limit) = await CompatBatch.PreviewAsync(dir, maximum, stop.Token);
            Print(new { resources, limit, plan.Ready, plan.Blocked, plan.Items });
            return plan.Ready > 0 ? 0 : 1;
        }
        await using var local = new RunnerHost(dir, deferController: true) { AllowServer = Opt("--allow-server") != null };
        if (Opt("--consent-project") is { } source) local.UseProjectConsent(source);
        var summary = await CompatBatch.RunAsync(local, plan, maximum, TimeSpan.FromSeconds(window),
            Opt("--resume"), retry, stop.Token);
        Print(summary);
        return stop.IsCancellationRequested ? 130 : summary.Status == "PASS" ? 0 : 1;
    }
    if (verb == "inspect")
    {
        var catalog = new Runner.Build.ReleaseCatalog(Required("--manifest"));
        var report = catalog.Check(Opt("--target"), stop.Token);
        Print(report);
        return report.Failed == 0 ? 0 : 1;
    }
    TestPlan? selected = null;
    int WriteCoverage(IReadOnlyList<Observation> rows)
    {
        var folder = Path.Combine(dir, "reports", "check-" + Guid.NewGuid().ToString("N"));
        int exitCode = Reports.Write(folder, selected!, rows);
        Print(new { exitCode, reportPath = Path.Combine(folder, "report.md"), selected!.Cases, selected.Unimplemented });
        return exitCode;
    }
    if (verb is "plan" or "check")
    {
        bool git = Opt("--affected") != null || Opt("--base") != null;
        bool incremental = git || Opt("--changed") != null;
        var mode = Opt("--mode") ?? "fast";
        if (incremental && (mode != "fast" || Opt("--cases") != null || git && Opt("--changed") != null))
            throw new ArgumentException("增量选择仅用于 fast，请只选择一种变更来源");
        var cases = Opt("--cases")?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
        if (Opt("--cases") != null && cases.Length == 0) throw new ArgumentException("用例不能为空");
        selected = Reports.Plan(mode, cases,
            git ? await ProjectChanges.ReadAsync(Required("--project"), Opt("--base") ?? "HEAD", stop.Token) :
            Opt("--changed") is { } paths ? File.ReadLines(paths).Select(line => line.Trim()).Where(line => line != "") : null);
        if (verb == "plan")
        {
            Print(selected);
            return 0;
        }
        if (selected.NoChanges) return WriteCoverage([]);
    }
    if (verb == "status")
    {
        Print(JobStore.Read(dir).Select(j => j.View));
        return 0;
    }
    if (verb == "verify")
    {
        if (Opt("--batch") is { } batchId)
        {
            if (Opt("--job") != null) throw new ArgumentException("请选择一项任务或一个批次");
            int cases = SessionManifest.ReplayBatch(JobStore.Read(dir), batchId);
            Print(new { batchId, cases, status = "PASS" });
            return 0;
        }
        var jobId = Required("--job");
        var archived = JobStore.Read(dir).SingleOrDefault(j => j.View.Id == jobId)
            ?? throw new ArgumentException("未找到该任务");
        var session = SessionManifest.Replay(archived);
        Print(new { jobId, session.Task.RunId, session.Task.PlanId, session.Task.Plan.Cases,
            frameSha256 = session.Bundle == null ? session.FrameSha256 : null,
            bundleSha256 = session.Bundle?.Sha256, status = "PASS" });
        return 0;
    }
    if (verb == "serve") Required("--listen");
    if (verb is "boot" or "check") Required("--project");
    if (verb is "update" or "rollback")
    {
        if (verb == "update")
            await OfflineUpdate.StageAsync(dir, Required("--file"), Required("--sha256"), stop.Token);
        OfflineUpdate.ApplyOnExit(dir, verb == "rollback");
        Print(new { pending = verb });
        return 0;
    }
    await using var host = new RunnerHost(dir, verb != "worker" && Opt("--no-local") == null, deferController: true);
    if (verb == "eula")
    {
        if (Opt("--accept") != null && Opt("--revoke") != null) throw new ArgumentException("两种授权操作不能同时指定");
        if (Opt("--accept") != null || Opt("--revoke") != null) host.SetEulaConsent(Opt("--accept") != null);
        Print(new { accepted = host.EulaAccepted, url = RunnerHost.EulaUrl });
        return 0;
    }
    if (verb == "export") { Print(new { path = await host.ExportAsync(Required("--output")) }); return 0; }
    if (verb == "build")
    {
        var project = Required("--project");
        var progress = new Progress<string>(Console.Error.WriteLine);
        Print(Opt("--build") != null ? await Runner.Build.ForgeBuild.BuildAsync(project, dir, progress, stop.Token)
            : await Runner.Build.ForgeBuild.PrepareAsync(project, dir, progress, stop.Token));
        return 0;
    }
    if (Opt("--memory") is { } memory) host.MemoryLimitMb = int.Parse(memory);
    if (Opt("--consent-project") is { } consent) host.UseProjectConsent(consent);
    host.AllowServer = Opt("--allow-server") != null;
    host.AllowNetwork = Opt("--allow-network") != null;
    if (verb == "server-check")
    {
        if (!host.AllowServer || !host.EulaAccepted)
            throw new UnauthorizedAccessException("需要 --allow-server 和本机有效的专服授权");
        var catalog = new Runner.Build.ReleaseCatalog(Required("--manifest"));
        var mod = catalog.Inspect(Required("--target"));
        var plugin = Opt("--with-plugin") == null ? null : catalog.Inspect("bukkit-1.16.5");
        var probe = new Runner.Minecraft.LocalServerProbe(mod.Loader, Opt("--minecraft") ?? mod.Minecraft,
            Required("--loader-version"), Required("--java-home"), Required("--runtime"), mod.Path, mod.Sha256,
            Opt("--arclight") != null, plugin?.Path, plugin?.Sha256);
        var path = await probe.RunAsync(dir, () => host.AllowServer && host.EulaAccepted, stop.Token);
        Print(new { status = "PASS", mod.Target, probe.Minecraft, probe.LoaderVersion, reportPath = path });
        return 0;
    }
    if (verb != "worker") host.ResumeController();
    if (Opt("--listen") is { } url)
    {
        await host.ListenAsync(url);
        // The single-use code goes only to the controller console, never to reports or diagnostic files.
        Print(new { host.Address, host.Fingerprint, pairingCode = host.CreatePairingCode(), expiresInSeconds = 300 });
    }
    if (verb == "worker")
    {
        await PairWorker(host);
        var existing = JobStore.Read(dir).Where(j => j.View.Finished).Select(j => (j.View.Id, j.View.Attempt)).ToHashSet();
        host.StartWorker(Opt("--once") != null);
        string? previous = null;
        while (!stop.IsCancellationRequested)
        {
            if (host.WorkerStatus != previous) Print(new { status = previous = host.WorkerStatus });
            if (Opt("--once") != null && host.Jobs.FirstOrDefault(j => j.Finished && !existing.Contains((j.Id, j.Attempt))) is { } result)
            {
                Print(result);
                return result.Status == "PASS" ? 0 : 1;
            }
            await Task.Delay(500, stop.Token);
        }
        return 0;
    }
    if (verb == "serve")
    {
        await Task.Delay(Timeout.Infinite, stop.Token);
        return 0;
    }

    var seconds = int.Parse(Opt("--timeout") ?? "1800");
    stop.CancelAfter(TimeSpan.FromSeconds(seconds));
    string? retryId = null;
    if (verb == "retry")
    {
        retryId = Required("--job");
        await host.RetryAsync(retryId);
    }
    string? batch = verb switch
    {
        "check" => await host.QueuePlanAsync(Required("--project"), selected!, Opt("--build") != null),
        "resume" => Required("--batch"),
        "retry" => host.Jobs.Single(j => j.Id == retryId).BatchId,
        _ => null
    };
    if (!string.IsNullOrEmpty(batch))
    {
        var steps = new Dictionary<string,string>();
        Console.Error.WriteLine($"Batch {batch}");
        while (!stop.IsCancellationRequested)
        {
            var state = host.Batches.SingleOrDefault(b => b.Id == batch) ?? throw new ArgumentException("未找到批次");
            foreach (var row in host.Jobs.Where(j => j.BatchId == batch).Reverse())
            {
                if (steps.GetValueOrDefault(row.Id) != row.Step)
                    Console.Error.WriteLine($"{row.Cases}  {row.Status}  {steps[row.Id] = row.Step}");
            }
            if (state.Finished) { Print(state); return state.Status == "PASS" ? 0 : 1; }
            await Task.Delay(500);
        }
        host.CancelBatch(batch);
        Print(host.Batches.Single(b => b.Id == batch));
        return 1;
    }
    var id = retryId ?? await host.QueueBootAsync(Required("--project"));
    string? last = null;
    while (!stop.IsCancellationRequested)
    {
        var job = host.Jobs.Single(j => j.Id == id);
        if (last != job.Step) Console.Error.WriteLine($"{job.Status}  {last = job.Step}");
        if (job.Finished)
        {
            Print(job);
            return job.Status == "PASS" ? 0 : 1;
        }
        await Task.Delay(250);
    }
    host.Cancel(id);
    Print(host.Jobs.Single(j => j.Id == id));
    return 1;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
catch (Exception ex)
{
    if (baseline) Print(new { status = "ERROR", error = ex.Message });
    else Console.Error.WriteLine(ex.Message);
    return 2;
}

file sealed class ConsoleProgress : IProgress<string>
{
    public void Report(string value) => Console.Error.WriteLine(value);
}
