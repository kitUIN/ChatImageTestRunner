using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using Runner.Controller;
using Runner.Core;
using Runner.Minecraft;
using Runner.Services;
using Runner.Services.Suites;
using Runner.Storage;

// Only the trusted, locally configured profile supplies paths, permissions and host settings.
internal static class BaselineCli
{
    private sealed record Profile(string Project, bool Build, int Memory, int Timeout, bool AllowServer,
        bool AllowNetwork, string? ConsentProject, string? Listen, bool Local, string? Identity = null,
        string? Preferred = null, string? Publisher = null, bool WorkConserving = false);
    private sealed record Submission(Profile Profile, string PlanSha256, DateTimeOffset SubmittedAt,
        string Name, Dictionary<string, string[]> Tasks);
    private sealed record Owner(int Pid, long Started);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static void Print(object value) => Console.WriteLine(JsonSerializer.Serialize(value, Json));

    private static void Save<T>(string path, T value, bool replace = false)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, Protocol.Encode(value));
        File.Move(temp, path, replace);
    }

    public static async Task<int> RunAsync(string verb, string dir, Dictionary<string, string> options,
        TimeSpan? timeout, CancellationToken ct)
    {
        try
        {
            string Need(string key) => options.GetValueOrDefault(key) ?? throw new ArgumentException($"缺少 {key}");
            bool Has(string key) => options.ContainsKey(key);
            var config = Path.Combine(dir, "baseline.json");
            if (verb == "baseline-config")
            {
                string project = Path.GetFullPath(Need("--project"));
                if (!Directory.Exists(project)) throw new DirectoryNotFoundException("工程目录不存在");
                int memory = int.Parse(options.GetValueOrDefault("--memory") ?? "8192");
                if (memory is < 1024 or > 65536) throw new ArgumentException("--memory 取值 1024–65536");
                if (Has("--no-local") && !Has("--listen")) throw new ArgumentException("--no-local 需要指定 --listen");
                if (Has("--work-conserving") && (!Has("--prefer-node") || Has("--no-local")))
                    throw new ArgumentException("--work-conserving 需要 --prefer-node 和本机执行，不能使用 --no-local");
                if (Has("--prefer-node") != Has("--publisher-dir") ||
                    Has("--prefer-node") && (!Has("--listen") || !Guid.TryParseExact(Need("--prefer-node"), "N", out _)))
                    throw new ArgumentException("首选节点需要 --listen、--prefer-node <已配对编号> 和 --publisher-dir");
                if (Has("--identity-dir") && !File.Exists(Path.Combine(Need("--identity-dir"), "network", "controller.bin")))
                    throw new ArgumentException("缺少已有主节点身份");
                var profile = new Profile(project, Has("--build"), memory, (int)(timeout?.TotalSeconds ?? 7200),
                    Has("--allow-server"), Has("--allow-network"),
                    Has("--consent-project") ? Path.GetFullPath(Need("--consent-project")) : null,
                    options.GetValueOrDefault("--listen"), !Has("--no-local"),
                    Has("--identity-dir") ? Path.GetFullPath(Need("--identity-dir")) : null,
                    options.GetValueOrDefault("--prefer-node"),
                    Has("--publisher-dir") ? Path.GetFullPath(Need("--publisher-dir")) : null, Has("--work-conserving"));
                Directory.CreateDirectory(dir);
                Save(config, profile, true);
                Print(new { status = "CONFIGURED", config, profile });
                return 0;
            }

            if (verb == "baseline-node")
            {
                var p = Protocol.Decode<Profile>(File.ReadAllText(config));
                if (p.Preferred == null || p.Publisher == null || p.Listen == null)
                    throw new InvalidOperationException("请先配置首选执行节点");
                await using var probe = new RunnerHost(dir, false, true, false, p.Identity);
                var capacity = await probe.ListenForBaselineAsync(p.Listen, p.Preferred, p.Publisher,
                    timeout ?? TimeSpan.FromSeconds(60), ct);
                Print(new { status = "CONNECTED", node = probe.Devices.Single(d => d.Id == p.Preferred).Name, capacity });
                return 0;
            }

            string id = verb == "baseline" ? Guid.NewGuid().ToString("N") : Need("--run");
            var run = new Run(dir, id);
            if (verb == "baseline")
            {
                if (Has("--preview") && Has("--detach")) throw new ArgumentException("--preview 与 --detach 不能同时指定");
                var suite = SuiteRun.Load(Need("--plan"), new(), ct, checksOnly: true);
                if (Has("--preview"))
                {
                    Print(new { version = 1, suite.Name, suite.PlanSha256, suite.Tasks });
                    return 0;
                }
                if (!File.Exists(config)) throw new InvalidOperationException("请先在执行主机运行 baseline-config");
                var profile = Protocol.Decode<Profile>(File.ReadAllText(config));
                suite.Stage(dir, id);
                var submission = new Submission(profile, suite.PlanSha256, DateTimeOffset.UtcNow, suite.Name,
                    suite.Tasks.ToDictionary(t => t.Id, t => t.Items));
                Save(run.Input, submission);
                using var supervisor = run.Start("_baseline");
                if (!File.Exists(run.Result))
                    Save(run.OwnerFile, new Owner(supervisor.Id, supervisor.StartTime.ToUniversalTime().Ticks));
                if (Has("--detach"))
                {
                    Print(new { runId = id, status = "SUBMITTED", suite.PlanSha256, resultPath = run.Result });
                    return 0;
                }
            }
            if (!File.Exists(run.Input)) throw new ArgumentException("没有找到这次基础回归");
            return verb switch
            {
                "_baseline" => await run.SuperviseAsync(),
                "_baseline-worker" => await run.ExecuteAsync(),
                _ => await run.WaitAsync(verb == "cancel", timeout, ct)
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Print(new { status = "ERROR", error = ex.Message });
            return 2;
        }
    }

    private sealed class Run(string dir, string id)
    {
        private readonly string folder = SuiteResult.Folder(dir, id);
        public string Input => Path.Combine(folder, "submission.json");
        public string Result => Path.Combine(folder, "result.json");
        public string OwnerFile => Path.Combine(folder, "owner.json");
        private string Cancel => Path.Combine(folder, "cancel");
        private Submission Request => Protocol.Decode<Submission>(File.ReadAllText(Input));
        public Process Start(string command) => DetachedProcess.StartCli(command, "--data-dir", dir, "--run", id);

        // Publish a terminal, non-passing report even when the executor never opened the project.
        private int Stop(string status, string detail)
        {
            var request = Request;
            var tasks = request.Tasks.Select(t => new SuiteTaskResult(t.Key, "check", status,
                t.Value.Select(i => new SuiteItemResult(i, "NOT_RUN", detail)).ToArray(), detail)).ToArray();
            int code = status switch { "CANCELLED" => 130, "TIMEOUT" or "BLOCKED" => 1, _ => 2 };
            var report = new SuiteResult(1, request.Name, id, request.PlanSha256, request.SubmittedAt,
                DateTimeOffset.UtcNow, status, code, Result, tasks, Protocol.SessionTarget, detail);
            try { report.Publish(); }
            catch (IOException) when (File.Exists(Result)) { return SuiteResult.Read(dir, id).ExitCode; }
            return code;
        }

        public async Task<int> SuperviseAsync()
        {
            using var lease = File.Open(Path.Combine(folder, "started"), FileMode.CreateNew, FileAccess.Write);
            try
            {
                if (File.Exists(Cancel)) return Stop("CANCELLED", "派发前取消");
                var budget = TimeSpan.FromSeconds(Request.Profile.Timeout);
                using var worker = Start("_baseline-worker");
                using var guard = GuardWorker(worker);
                var exited = worker.WaitForExitAsync();
                var elapsed = Stopwatch.StartNew();
                // Allow the executor to drain active jobs and close the store before applying the hard limit.
                while (!exited.IsCompleted && elapsed.Elapsed < budget && !File.Exists(Cancel))
                    await Task.WhenAny(exited, Task.Delay(500));
                if (!exited.IsCompleted && await Task.WhenAny(exited, Task.Delay(30000)) != exited)
                {
                    worker.Kill(entireProcessTree: true);
                    await exited;
                    return Stop(File.Exists(Cancel) ? "CANCELLED" : "TIMEOUT", "执行进程超出收尾时限");
                }
                await exited;
                return File.Exists(Result) ? SuiteResult.Read(dir, id).ExitCode :
                    Stop("INTERRUPTED", $"执行进程提前退出，退出码 {worker.ExitCode}");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return Stop("INTERRUPTED", ex.Message);
            }
        }

        private static IDisposable GuardWorker(Process worker)
        {
            try { return ProcessGuard.Attach(worker); }
            catch
            {
                // A detached executor must never keep running after supervision failed to start.
                try { worker.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (worker.HasExited) { }
                worker.WaitForExit();
                throw;
            }
        }

        public async Task<int> ExecuteAsync()
        {
            using var once = File.Open(Path.Combine(folder, "executing"), FileMode.CreateNew, FileAccess.Write);
            try
            {
                var request = Request;
                var p = request.Profile;
                var suite = SuiteRun.Load(Path.Combine(folder, "plan.json"), new(p.Project, Build: p.Build),
                    default, checksOnly: true);
                if (suite.PlanSha256 != request.PlanSha256) throw new InvalidDataException("计划快照已改变");
                using var stop = new CancellationTokenSource();
                void CheckCancel()
                {
                    if (File.Exists(Cancel)) stop.Cancel();
                }
                await using var signal = new Timer(_ => CheckCancel(), null, 500, 500);
                CheckCancel();
                SuiteResult result;
                await using (var host = new RunnerHost(dir, p.Local, deferController: true, loadHistory: false, identityDir: p.Identity)
                {
                    MemoryLimitMb = p.Memory, AllowServer = p.AllowServer, AllowNetwork = p.AllowNetwork
                })
                {
                    if (p.ConsentProject != null && suite.Tasks.Any(t => t.Check!.Sessions.Any(s => s.ServerSlots > 0)))
                        host.UseProjectConsent(p.ConsentProject);
                    if (suite.NeedsController && p.Listen != null)
                    {
                        if (p.Preferred == null) await host.ListenAsync(p.Listen);
                        else if (p.WorkConserving)
                            await host.StartBaselineListenerAsync(p.Listen, p.Preferred, p.Publisher!, workConserving: true);
                        else await host.ListenForBaselineAsync(p.Listen, p.Preferred, p.Publisher!,
                            TimeSpan.FromSeconds(Math.Min(60, p.Timeout)), stop.Token);
                    }
                    result = await suite.RunStagedAsync(host, id, stop.Token, TimeSpan.FromSeconds(p.Timeout));
                    result = Verify(result, dir);
                }
                result.Publish();
                return result.ExitCode;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return Stop("BLOCKED", ex.Message);
            }
        }

        public async Task<int> WaitAsync(bool cancel, TimeSpan? limit, CancellationToken ct)
        {
            if (!File.Exists(Result))
            {
                if (cancel) File.WriteAllText(Cancel, "cancel");
                var owner = Protocol.Decode<Owner>(File.ReadAllText(OwnerFile));
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (limit != null) wait.CancelAfter(limit.Value);
                try
                {
                    using var process = Process.GetProcessById(owner.Pid);
                    if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == owner.Started)
                        await process.WaitForExitAsync(wait.Token);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { /* already exited */ }
                catch (OperationCanceledException) when (wait.IsCancellationRequested)
                {
                    Print(new { runId = id, status = ct.IsCancellationRequested ? "WAIT_CANCELLED" : "WAIT_TIMEOUT", resultPath = Result });
                    return ct.IsCancellationRequested ? 130 : 1;
                }
                if (!File.Exists(Result)) Stop("INTERRUPTED", "监护进程已提前退出");
            }
            var saved = SuiteResult.Read(dir, id);
            Console.WriteLine(saved.ToJson());
            return saved.ExitCode;
        }
    }

    private static SuiteResult Verify(SuiteResult result, string dir)
    {
        IReadOnlyList<Job>? records = null;
        bool failed = false;
        var tasks = result.Tasks.Select(task =>
        {
            if (task.Status != "PASS") return task;
            try
            {
                records ??= JobStore.Read(dir);
                var count = SessionManifest.ReplayBatch(records, task.BatchId!);
                if (count != task.Items.Count(i => i.Status != "N/A") || task.Items.Any(i => i.Status is not ("PASS" or "N/A") || i.Unstable))
                    throw new InvalidDataException("复核数量或稳定性与计划不符");
                return task with { VerifiedCases = count };
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failed = true;
                string detail = "归档证据复核失败，" + ex.Message;
                return task with { Status = "INCONCLUSIVE", Detail = detail, VerifiedCases = 0,
                    Items = task.Items.Select(i => i.Status == "N/A" ? i : i with { Status = "INCONCLUSIVE", Detail = detail }).ToArray() };
            }
        }).ToArray();
        return result with { Target = Protocol.SessionTarget, Tasks = tasks,
            Status = failed && result.ExitCode == 0 ? "INCONCLUSIVE" : result.Status,
            ExitCode = failed && result.ExitCode == 0 ? 1 : result.ExitCode };
    }
}
