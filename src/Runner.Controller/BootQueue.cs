using System.Text;
using Runner.Core;
using Runner.Reporting;
using Runner.Storage;
using Runner.Testing;

namespace Runner.Controller;

/// <summary>Serializes admission, leases and acceptance of evidence for complete client sessions.</summary>
public sealed partial class BootQueue
{
    private readonly Lock gate = new();
    private readonly JobStore store;
    private readonly string dataDir;
    private readonly TimeProvider clock;
    private readonly Dictionary<string, Job> jobs;
    private readonly Dictionary<string, PreparedBoot> prepared = [];
    private readonly Dictionary<string, (DateTimeOffset Time, string Status)> nodes = [];
    private string? primary;
    private bool workConserving;
    private Capacity? primaryCapacity;
    private readonly TaskCompletionSource<Capacity> primaryReady = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Prefer(string id, bool workConserving = false)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("需要已配对的主执行节点编号");
        lock (gate)
        {
            if (primary != null || jobs.Count != 0) throw new InvalidOperationException("派发前才能选择主执行节点");
            primary = id;
            this.workConserving = workConserving;
        }
    }

    public Task<Capacity> PreferredReady => primaryReady.Task;

    // Keep the first session and at least two out of three offers on the preferred node
    // when it has capacity. Never reassign a session that still has a live owner.
    private bool ReserveForPrimary(string node, BootPlan plan)
    {
        if (primary == null || node == primary) return false;
        if (node != "local") return true;
        if (workConserving) return false;
        if (primaryCapacity == null) return true;
        var assigned = jobs.Values.Where(j => j.Owner?.Node == primary).ToArray();
        bool busy = assigned.Any(j => !j.View.Finished && j.Expires > Now);
        if (!busy && (Now - nodes[primary].Time).TotalSeconds >= 15) return false;
        if (primaryCapacity.Missing(plan) != null) return false;
        return !busy || assigned.Length < 2 * (1 + jobs.Values.Count(j => j.Owner?.Node == "local"));
    }
    private DateTimeOffset Now => clock.GetUtcNow();

    public BootQueue(string dataDir, JobStore store, TimeProvider? clock = null, bool loadHistory = true)
    {
        this.store = store;
        this.dataDir = dataDir;
        this.clock = clock ?? TimeProvider.System;
        jobs = loadHistory ? JobStore.Read(dataDir).Where(j => j.Project != "").Reverse().ToDictionary(j => j.View.Id) : [];
        foreach (var id in jobs.Values.Select(j => j.View.BatchId).Where(v => v.Length > 0).Distinct())
            RefreshBatch(id);
    }

    public JobView[] History
    {
        get { lock (gate) return jobs.Values.Reverse().Select(j => j.View).ToArray(); }
    }

    public Job[] Pending
    {
        get { lock (gate) return jobs.Values.Where(j => !j.View.Finished).ToArray(); }
    }

    private Job Save(Job job)
    {
        if (jobs.TryGetValue(job.View.Id, out var previous) && previous == job) return job;
        store.Write(job);
        jobs[job.View.Id] = job;
        if (previous?.View != job.View)
            store.Log($"{job.View.Id[..8]}  {job.View.Status}  {job.View.Step}");
        return job;
    }

    public Job Enqueue(string project)
    {
        var view = new JobView(Guid.NewGuid().ToString("N"), "PREPARING", "核验发布包与测试驱动", "", "", "");
        lock (gate) return Save(new Job(Path.GetFullPath(project), view));
    }

    public void Progress(string id, string step)
    {
        lock (gate)
        {
            var j = jobs[id];
            if (j.View.Status == "PREPARING" && j.Owner is null)
                Save(j with { View = j.View with { Step = step } });
        }
    }

    public void Ready(string id, PreparedBoot boot)
    {
        lock (gate)
        {
            var j = jobs[id];
            if (j.View.Finished) return;
            if ((boot.Plan.BatchId ?? "") != j.View.BatchId || string.Join(',', boot.Plan.Cases) != j.View.Cases)
                throw new InvalidDataException("所选测试与任务不一致");
            if (j.View.BatchId != "" && jobs.Values.Any(other => other.View.BatchId == j.View.BatchId &&
                other.Plan is { } prior && (prior.Release != boot.Plan.Release || prior.Driver != boot.Plan.Driver ||
                prior.CoreSha256 != boot.Plan.CoreSha256 || prior.RuntimeSha256 != boot.Plan.RuntimeSha256)))
            {
                End(j, "BLOCKED", "同一批次的制品、驱动或核心库已变更");
                return;
            }
            if (j.Plan is not null && j.Plan != boot.Plan)
            {
                End(j, "BLOCKED", "恢复时原任务制品或依赖已变更，请创建新任务");
                return;
            }
            prepared[id] = boot;
            if (j.Owner is null)
                Save(j with { Plan = boot.Plan, View = j.View with { Status = "QUEUED", Step = "等待可用的客户端 Worker" } });
        }
    }

    public void Block(string id, string reason)
    {
        lock (gate) if (!jobs[id].View.Finished) End(jobs[id], "BLOCKED", reason);
    }

    public void BlockQueued(string id, string reason)
    {
        lock (gate)
            if (jobs[id] is { Owner: null, View.Status: "QUEUED" } waiting) End(waiting, "BLOCKED", reason);
    }

    public void Cancel(string id)
    {
        lock (gate)
            if (jobs.TryGetValue(id, out var job) && !job.View.Finished) End(job, "CANCELLED", "任务已取消");
    }

    public void Revoke(string node)
    {
        lock (gate)
        {
            nodes.Remove(node);
            foreach (var j in jobs.Values.Where(j => !j.View.Finished && j.Owner?.Node == node).ToArray())
                End(j, "BLOCKED", "执行节点已撤销，拒绝本轮回传");
        }
    }

    public string NodeStatus(string id)
    {
        lock (gate)
            return nodes.TryGetValue(id, out var n) && (Now - n.Time).TotalSeconds < 15 ? n.Status : "离线";
    }

    public string? FindFile(string node, string digest)
    {
        lock (gate)
        {
            var job = jobs.Values.FirstOrDefault(j => j.Owner?.Node == node && j.View.Status == "RUNNING" && j.Expires > Now);
            return job != null && prepared.TryGetValue(job.View.Id, out var boot)
                ? boot.Sources.GetValueOrDefault(digest) : null;
        }
    }

    public void Tick(bool localEnabled)
    {
        lock (gate)
        {
            foreach (var j in jobs.Values.Where(j => !j.View.Finished).ToArray())
            {
                if (j.Expires <= Now)
                {
                    if (j.View.Status == "QUEUED") Requeue(j, "上次分配未领取，重新排队");
                    else Save(j with { View = j.View with { Step = "租约已过期，等待原节点确认进程已清理" } });
                }
                else if (j.Owner is null && j.View.Status == "QUEUED" && !localEnabled &&
                    !nodes.Any(n => n.Key != "local" && (Now - n.Value.Time).TotalSeconds < 15))
                    Save(j with { View = j.View with { Step = "已关闭本机参与，等待远程 Worker 连接" } });
            }
        }
    }

    public Reply Exchange(string node, Request request)
    {
        lock (gate)
        {
            if (request is { Action: "poll", Capacity: { } capacity }) return Offer(node, capacity);
            var task = request.Task;
            if (task == null || task.Node != node || task.JobId == null ||
                !jobs.TryGetValue(task.JobId, out var job) || job.Owner != task)
                return new("stop");
            if (job.View.Finished)
                return request.Action == "finish" && request.Result?.Task == task &&
                    job.Receipt == Protocol.Digest(request.Result) && job.View.Status is "PASS" or "FAIL" or "BLOCKED"
                    ? new("ack", Reason: job.View.Status) : new("stop");
            if (request.Action == "cleaned")
            {
                Requeue(job, "原节点已清理，等待重新分配");
                return new("ack");
            }
            if (job.Expires <= Now) return new("stop");
            if (request.Action is "start" or "heartbeat")
            {
                if (request.Action == "heartbeat" && job.View.Status != "RUNNING") return new("stop");
                var step = request.Step switch
                {
                    "transfer" => "下载并校验依赖",
                    "launch" => "执行 " + job.View.Cases,
                    "restart" => "S02 原世界重启，核对标记",
                    "player-a" => "等待玩家 A 登录并协商协议",
                    "player-b" => "等待玩家 B 登录并协商协议",
                    "roster" => "核验双端同时在线与聊天",
                    "forward" => "A 向 B 发送素材并验证播放",
                    "reverse" => "B 向 A 反向发送素材",
                    "offline" => "发送者离线后首次下载与播放",
                    "reconnect" => "中断上传并重连，核验旧连接清理",
                    "evidence" => "采集并回传证据",
                    _ => "检查运行环境"
                };
                nodes[node] = (Now, step);
                Save(job with { View = job.View with { Status = "RUNNING", Step = step },
                    Expires = Now.AddSeconds(Protocol.LeaseSeconds) });
                return new("continue");
            }
            if (request.Action != "finish" || job.View.Status != "RUNNING" ||
                request.Result is not { } result || result.Task != task) return new("stop");
            Review(job, result);
            return new("ack", Reason: jobs[job.View.Id].View.Status);
        }
    }

    private Reply Offer(string node, Capacity c)
    {
        nodes[node] = (Now, c.AllowBoot || c.AllowNetwork || c.AllowServer ? "空闲" : "暂停接单");
        if (node == primary)
        {
            primaryCapacity = c;
            primaryReady.TrySetResult(c);
        }
        var owned = jobs.Values.FirstOrDefault(j => !j.View.Finished && j.Owner?.Node == node);
        if (owned != null)
            return owned.View.Status == "QUEUED" && owned.Expires > Now && prepared.ContainsKey(owned.View.Id) && c.Missing(owned.Plan!) == null
                ? new("offer", owned.Owner) : new("wait", Reason: "等待先前任务完成清理");
        string? waiting = null;
        Job? job = null;
        foreach (var next in jobs.Values.Where(j => j.View.Status == "QUEUED" && j.Owner == null && prepared.ContainsKey(j.View.Id)).ToArray())
        {
            if (next.Plan!.IsNetwork && !CanRunNetwork(next)) continue;
            if (ReserveForPrimary(node, next.Plan)) continue;
            if (c.Missing(next.Plan) is not { } reason)
            {
                job = next;
                break;
            }
            waiting ??= reason;
            Save(next with { View = next.View with { Step = reason } });
        }
        if (job?.Plan == null)
        {
            if (waiting != null) nodes[node] = (Now, waiting);
            return new("wait", Reason: waiting);
        }
        var task = new Assignment(job.View.Id, node, Protocol.RunId(), job.Attempt + 1, job.Plan, Protocol.Digest(job.Plan));
        Save(job with { View = job.View with { Node = node, Step = "等待 Worker 确认领取", Attempt = task.Attempt },
            Owner = task, Attempt = task.Attempt, Expires = Now.AddSeconds(15) });
        return new("offer", task);
    }

    private void Requeue(Job job, string reason) => Save(job with { Owner = null, Expires = null,
        View = job.View with { Status = "QUEUED", Node = "", Step = reason } });

    private void Review(Job job, BootResult result)
    {
        var task = job.Owner!;
        if (task.Plan.Session != null && result.Failure == null)
        {
            ReviewSession(job, result);
            return;
        }
        var dir = Path.Combine(dataDir, "reports", task.JobId, task.RunId);
        string status = "PASS", detail = "已核验版本、制品、主菜单帧和正常退出";
        try
        {
            result.CheckFiles();
            string events = BootEvidence.ExtractLog(result.Log);
            if (events != result.Log) throw new InvalidDataException("驱动事件格式不合法");
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "events.log"), events, new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(dir, "boot.png"), result.Frame);
            File.WriteAllText(Path.Combine(dir, "session.json"), Protocol.Encode(
                new SessionManifest(task, result.ExitCode, result.LogSha256, result.FrameSha256)));
            if (result.Failure != null)
            {
                (status, detail) = result.Failure switch
                {
                    "cancelled" => ("CANCELLED", "Worker 已停止本次任务"),
                    "prepare" => ("BLOCKED", "节点未能准备或校验运行环境，请检查节点日志"),
                    "timeout" => ("FAIL", "游戏启动超时"),
                    _ => ("FAIL", "客户端执行失败，请检查节点现场")
                };
            }
            else
            {
                BootEvidence.Verify(task.RunId, task.Plan.Release.Sha256, result.ExitCode, events, result.Frame);
                if (jobs.Values.Any(j => j.FrameSha256 == result.FrameSha256 && j.View.Status == "PASS"))
                    throw new InvalidDataException("主菜单帧与先前会话重复");
            }
        }
        catch (InvalidDataException ex) { (status, detail) = ("FAIL", ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            (status, detail) = ("BLOCKED", "证据无法保存，请检查主节点存储空间与权限");
        }
        End(job with { Receipt = Protocol.Digest(result), FrameSha256 = result.FrameSha256 },
            status, detail, Directory.Exists(dir) ? dir : "");
    }

    private void End(Job job, string status, string detail, string evidence = "", CaseOutcome[]? results = null)
    {
        var dir = Path.Combine(dataDir, "reports", job.View.Id);
        string report = Path.Combine(dir, "report.md");
        int attempt = Math.Max((job.Outcomes?.LastOrDefault()?.Attempt ?? 0) + 1, job.Attempt);
        results ??= job.View.Cases.Split(',').Select(c => new CaseOutcome(c,
            status == "CANCELLED" ? "NOT_RUN" : status, detail, job.Owner?.RunId ?? "", job.View.Node, attempt)).ToArray();
        var history = (job.Outcomes ?? []).Concat(results).ToArray();
        try
        {
            var plan = Reports.Plan(job.Mode, job.View.Cases.Split(','));
            var rows = history.Select(ToObservation).ToList();
            if (job.Plan?.IsNetwork == true)
                rows.AddRange(jobs.Values.Where(j => j.View.BatchId == job.View.BatchId && j.Plan?.IsServer == true)
                    .SelectMany(j => j.Outcomes ?? []).Select(ToObservation));
            int reportExit = Reports.Write(dir, plan, rows);
            if (job.View.BatchId == "" && reportExit != 0 && status == "PASS")
            {
                status = "FAIL";
                detail = "本次重试通过，保留先前失败结论";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            detail = "无法保存报告，请检查磁盘空间和权限";
            status = "BLOCKED";
            report = "";
        }
        Save(job with { View = job.View with { Status = status, Step = detail, ReportPath = report,
            EvidencePath = evidence, Attempt = attempt }, Expires = null, Outcomes = history, Attempt = attempt });
        prepared.Remove(job.View.Id);
        if (job.View.BatchId != "") RefreshBatch(job.View.BatchId);
    }
}
