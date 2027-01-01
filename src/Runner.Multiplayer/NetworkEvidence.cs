using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Runner.Core;
using Runner.Testing;

namespace Runner.Multiplayer;

internal sealed class NetworkEvidence(NetworkPlan plan, Session session, string proof)
{
    private static readonly JsonSerializerOptions Strict = new(Protocol.Json) { NumberHandling = JsonNumberHandling.Strict };
    private readonly Dictionary<string, WireEvent[]> traces = [];
    private readonly Dictionary<string, Limits> limits = [];
    private readonly HashSet<string> references = [], digests = [], markers = [];
    private int control;

    private static void Require(bool valid, string reason)
    {
        if (!valid) throw new InvalidDataException(reason);
    }

    public static void CheckPaths(string root)
    {
        Require(!File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint), "联机证据根目录不允许链接");
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(Path.Combine(root, "proof")));
        while (stack.TryPop(out var directory))
        {
            Require(directory.Exists && !directory.Attributes.HasFlag(FileAttributes.ReparsePoint), "联机证据目录缺失或指向链接");
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                Require(!entry.Attributes.HasFlag(FileAttributes.ReparsePoint), "联机证据不允许链接");
                if (entry is DirectoryInfo subdirectory) stack.Push(subdirectory);
            }
        }
    }

    public static void Replay(string root, NetworkPlan plan, string caseId, bool wholeSession)
    {
        var folder = Path.Combine(root, "proof", "network");
        Require(!File.Exists(Path.Combine(folder, "partial.json")), "联机执行中断，未完成清理或采集");
        var bytes = WireEvent.ReadBytes(Path.Combine(folder, "session.json"), 65536);
        var session = JsonSerializer.Deserialize<Session>(bytes, Strict) ?? throw new InvalidDataException("缺少联机会话记录");
        Require(session.Lease == plan.Lease && session.Through == plan.Through && session.Exits.Length == 2 &&
                session.Controls.Length == 3 + plan.Steps.Length * (plan.Reconnect ? 6 : 4)
                    + (plan.Raw ? 2 : plan.Restart ? 1 : 0),
            "联机证据与本次任务、尝试或计划不符");
        var replay = new NetworkEvidence(plan, session, folder);
        replay.ReadClient("A", "B", session.Exits[0]);
        replay.ReadClient("B", "A", session.Exits[1]);
        replay.CheckServer(Path.Combine(root, "proof", "server-network.json"));
        replay.Expect(0, "READY", 6, 6, 1);

        // Earlier cases in a group share the clean exits and both complete timelines.
        // Only replay later transmissions for the cases that require them.
        int through = NetworkPlan.Count(caseId);
        if (plan.Duplex) replay.VerifyDuplex();
        else foreach (var step in plan.Steps.Take(through))
        {
            try { replay.VerifyTransfer(step, caseId, wholeSession); }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException($"{step.Case} 第 {step.Number} 步 {step.Asset}，{ex.Message}", ex);
            }
        }
        replay.control += (plan.Steps.Length - through) * 4;
        int end = plan.LastStep + 1;
        replay.Expect(end, "STOP_CLIENTS");
        replay.Expect(end, "STOP_SERVER", session.Exits[0].Events + 1, session.Exits[1].Events + 1);
    }

    private int Expect(int step, string action, int a = 0, int b = 0, int roster = 0)
    {
        var item = session.Controls[control++];
        Require(item == new Barrier(control, step, action, a, b, roster), $"第 {step} 步 {action} 放行顺序或事件序号错误");
        return control;
    }

    private void ReadClient(string role, string other, ClientExit exit)
    {
        var events = WireEvent.Read(Path.Combine(proof, role + ".jsonl"));
        traces[role] = events;
        bool reconnect = plan.Reconnect && role == "A" || plan.Raw && role == "B" || plan.Restart;
        int commands = 2 + 2 * plan.Steps.Length +
            (plan.Restart ? 1 : plan.Raw && role == "B" ? 2 : plan.Reconnect && role == "A" ? 4 : 0);
        Require(exit.Role == role && exit.Release == plan.Release && exit.Code == 0 && exit.Events == events.Length &&
                exit.Commands == commands && exit.Stop == session.Controls.Length - 1 &&
                exit.LoginReads >= 0 && exit.LoginReads <= (reconnect ? plan.Reconnect ? 3 : 2 : 1),
            $"玩家 {role} 的加载、登录或退出证据无效");

        int seq = 0, generation = 1, previous = 0;
        long time = 0;
        var ids = new HashSet<string>();
        foreach (var row in events)
        {
            Require(row.Step >= previous && row.Step <= previous + 1 && row.Step <= plan.LastStep &&
                    row.Text("case_id") == (row.Step == 0 ? "N01" : plan.Steps[row.Step - 1].Case) &&
                    row.Text("endpoint") == role && row.Text("session_id") == plan.Task.RunId &&
                    row.Seq == ++seq && row.Time >= time, $"玩家 {role} 的事件顺序、会话或步骤不符");
            if (reconnect && row.Step > 0 && row.Kind == "JOINED") generation++;
            Require(row.Number("generation") == generation, $"玩家 {role} 的连接代次不符");
            if (row.Kind is "PUT" or "GET") Require(ids.Add(row.Id), "重复使用传输编号");
            time = row.Time;
            previous = row.Step;
        }
        Require(previous == plan.LastStep, $"玩家 {role} 缺少联机步骤");

        var start = new EventCursor(events.TakeWhile(e => e.Step == 0).ToArray());
        var loaded = start.Take("LOADED");
        Require(loaded.Text("node") == plan.Node && loaded.Text("lease_id") == plan.Lease &&
                loaded.Text("jar_sha256") == plan.Task.Plan.Release.Sha256 && loaded.Text("runtime_mc") == "1.20.1",
            $"玩家 {role} 加载来源不符");
        var joined = start.Take("JOINED");
        Require(joined.Text("player") == NetworkPlan.Player(role) && joined.Text("world") == session.World,
            $"玩家 {role} 身份或世界不符");
        limits[role] = Limits.Negotiate(start);
        // Either JVM can observe the peer's chat before its own write.
        bool sentFirst = start.Next == "TEXT_SENT";
        var first = start.Take(sentFirst ? "TEXT_SENT" : "TEXT_RECEIVED");
        var second = start.Take(sentFirst ? "TEXT_RECEIVED" : "TEXT_SENT");
        var sent = sentFirst ? first : second;
        var received = sentFirst ? second : first;
        Require(sent.Text("message") == $"ci-{plan.Task.RunId}-{role}" &&
                received.Text("message") == $"ci-{plan.Task.RunId}-{other}" &&
                received.Text("from") == NetworkPlan.Player(other), "双向聊天消息或对端身份不符");
        start.Finish();
    }

    // ServerRuntime verifies the independent process, class sources, ordered console
    // records and port release. Join those records to the client observations here.
    private void CheckServer(string path)
    {
        var server = JsonElement.Parse(WireEvent.ReadBytes(path, 128 << 10));
        Require(server.GetProperty("runId").GetString() == plan.Task.RunId &&
                server.GetProperty("world").GetString() == session.World && server.GetProperty("port").GetInt32() == session.Port,
            "客户端与专服不是同一次运行、世界或端口");
        var chat = server.GetProperty("chat").EnumerateArray().ToArray();
        if (plan.Restart)
        {
            var next = JsonElement.Parse(WireEvent.ReadBytes(Path.Combine(Path.GetDirectoryName(path)!,
                "server-network-restart.json"), 128 << 10));
            var resumed = next.GetProperty("chat").EnumerateArray().ToArray();
            Require(chat.Length == 3 && resumed.Length == 1 &&
                next.GetProperty("events")[7].GetProperty("line").GetInt32() < resumed[0].GetProperty("line").GetInt32(),
                "重启前后必须各发送一次附件，重启后需先确认两端在线");
            chat = [.. chat, .. resumed];
        }
        Require(chat.Length == plan.Steps.Length + 2, "专服实际发言次数不符");
        foreach (var (role, rows) in traces)
        {
            var sent = rows.Where(e => e.Kind is "TEXT_SENT" or "CHAT_SENT")
                .Select(e => Protocol.Hash(Encoding.UTF8.GetBytes(e.Text("message"))));
            var echoed = chat.Where(c => c.GetProperty("role").GetString() == role).Select(c => c.GetProperty("sha256").GetString());
            Require(sent.SequenceEqual(echoed), $"专服转发与玩家 {role} 的发言不一致");
        }
        var senders = chat.Skip(2).Select(c => c.GetProperty("role").GetString());
        Require(chat[0].GetProperty("role").GetString() != chat[1].GetProperty("role").GetString() &&
                (plan.Duplex ? senders.Order() : senders).SequenceEqual(plan.Steps.Select(t => t.Sender)),
            "专服聊天方向或顺序错误");

        var rosters = server.GetProperty("events").EnumerateArray()
            .Where(e => e.GetProperty("text").GetString()!.StartsWith("There are ", StringComparison.Ordinal))
            .Skip(1).Select(e => e.GetProperty("line").GetInt32()).ToArray();
        int[] lines = chat.Select(c => c.GetProperty("line").GetInt32()).ToArray();
        Require(rosters.Length == (plan.Reconnect ? 5 : plan.Raw ? 3 : plan.Through == "N06" ? 2 : 1) && rosters[0] < lines[0],
            "双端同时在线的记录缺失或晚于聊天");
        if (plan.Raw) Require(lines[1] < rosters[1] && rosters[2] < lines[2], "B 重连时机错误");
        if (plan.Through == "N06") Require(rosters[1] > lines[^1], "发送者在最后一条消息前已经离开");
        if (plan.Reconnect)
            for (int i = 1; i <= 2; i++)
                Require(lines[i] < rosters[2 * i - 1] && rosters[2 * i] < lines[i + 1], "专服离线与重连名单不在两次提交之间");
    }

    private byte[] Original(Transfer step, bool cut)
    {
        string name = cut ? "interrupted.bin" : "source.bin";
        var bytes = WireEvent.ReadBytes(Path.Combine(proof, step.DirectoryName, name), 1 << 20);
        string seed = plan.Seed(step.Sender), id = cut ? "R01-cut" : step.Case;
        string marker = MediaFrames.Marker(seed, step.Sender, id, step.Number, step.Asset);
        Require(markers.Add(marker) && digests.Add(Protocol.Hash(bytes)) &&
                bytes.AsSpan().SequenceEqual(MediaFrames.Generate(seed, step.Sender, id, step.Number, step.Asset)),
            "发送素材被复用或与本次任务不匹配");
        return bytes;
    }

    private int Reconnect(Transfer step, EventCursor up)
    {
        int n = step.Number;
        int interrupt = Expect(n, "INTERRUPT");
        Require(up.Take("INTERRUPT_BEGIN").Number("barrier") == interrupt, "断线上传提前开始");
        var bytes = Original(step, true);
        var (left, _) = TransportProof.Check(up, limits["A"], bytes, true, cut: n);
        var point = WireEvent.Breakpoint(Path.Combine(proof, step.DirectoryName, "breakpoint.json"));
        Require(point.Id == left.Id && point.Number("barrier") == interrupt &&
                point.Kind == (n == 1 ? "UPLOAD_CUT" : "STORED_HELD"), "中断位置或传输编号不符");
        if (n == 2)
            Require(point.Hash == Protocol.Hash(bytes) && point.Number("ttl_seconds") > 0 &&
                    point.Ref.EndsWith(".gif", StringComparison.Ordinal) && references.Add(point.Ref),
                "暂扣的 STORED 引用、摘要或有效期不符");
        int resume = Expect(n, "RESUME", left.Seq, roster: n * 2);
        var join = up.Take("JOINED");
        Require(join.Number("barrier") == resume && join.Text("player") == NetworkPlan.Player("A") &&
                join.Text("world") == session.World, "重新入服时机、玩家或世界不符");
        limits["A"] = Limits.Negotiate(up);
        var drained = up.Take("DRAINED");
        Require(drained.Id == left.Id && drained.Flag("draft_unchanged"), "旧上传回调未正确清理");
        return drained.Seq;
    }

    private void VerifyDuplex()
    {
        // Local monotonic clocks are unrelated. Both ACCEPTs must already be held
        // at the coordinator's unlock barrier, before either upload can send DATA.
        var rows = traces.ToDictionary(p => p.Key, p => p.Value.Where(e => e.Step == 1).ToArray());
        int start = Expect(1, "DUAL");
        int unlock = Expect(1, "UNLOCK", rows["A"].Single(e => e.Kind == "ACCEPT_HELD").Seq,
            rows["B"].Single(e => e.Kind == "ACCEPT_HELD").Seq);
        var uploads = new Dictionary<string, (WireEvent Moved, WireEvent Stored, byte[] Bytes)>();
        var transferIds = new HashSet<string>();
        foreach (var step in plan.Steps)
        {
            var own = rows[step.Sender].TakeWhile(e => e.Kind != "PERMITTED").ToArray();
            var accepted = own.Single(e => e.Kind == "ACCEPT");
            var held = own.Single(e => e.Kind == "ACCEPT_HELD");
            var released = own.Single(e => e.Kind == "UNLOCKED");
            Require(accepted.Id == held.Id && held.Id == released.Id && transferIds.Add(held.Id) &&
                held.Seq == accepted.Seq + 1 && released.Seq > held.Seq && released.Number("barrier") == unlock &&
                own.First(e => e.Kind == "DATA").Seq > released.Seq &&
                own.Single(e => e.Kind == "CHAT_RECEIVED").Seq > held.Seq, "没有证明两个上传同时处于进行中");
            var up = new EventCursor(own.Where(e => e.Kind is not ("CHAT_RECEIVED" or "ACCEPT_HELD" or "UNLOCKED")).ToArray());
            var begin = up.Take("DUPLEX_BEGIN");
            Require(begin.Number("barrier") == start && begin.Text("file_name") == "shared.gif", "未使用同名源文件");
            var bytes = Original(step, false);
            var (stored, _) = TransportProof.Check(up, limits[step.Sender], bytes, true);
            Require(references.Add(stored.Ref) && stored.Ref.EndsWith(".gif", StringComparison.Ordinal), "双向引用混用");
            string message = $"[[CICode,url={stored.Ref},name=Probe-1]]";
            while (up.Next == "SUGGEST") Require(up.Take("SUGGEST").Text("message") == message, "建议请求泄露本机输入");
            var sent = up.Take("CHAT_SENT");
            var received = rows[step.Receiver].Single(e => e.Kind == "CHAT_RECEIVED");
            Require(sent.Text("message") == message && received.Text("message") == message &&
                received.Text("from") == NetworkPlan.Player(step.Sender), "并发提交的引用或身份不符");
            int move = step.Sender == "A" ? Expect(1, "MOVE", sent.Seq, received.Seq) : Expect(1, "MOVE", received.Seq, sent.Seq);
            var moved = up.Take("SOURCE_MOVED");
            Require(moved.Number("barrier") == move && moved.Flag("original_missing") && moved.Hash == stored.Hash,
                "并发上传后源文件未移走");
            up.Finish();
            uploads.Add(step.Sender, (moved, stored, bytes));
        }
        foreach (var step in plan.Steps)
        {
            var (moved, stored, bytes) = uploads[step.Sender];
            var down = new EventCursor(rows[step.Receiver].SkipWhile(e => e.Kind != "PERMITTED").ToArray());
            VerifyDownload(step, step.Case, true, down, moved, stored, bytes, false);
        }
    }

    private void VerifyTransfer(Transfer step, string caseId, bool wholeSession)
    {
        int n = step.Number;
        string sender = step.Sender, receiver = step.Receiver;
        var up = new EventCursor(traces[sender].Where(e => e.Step == n).ToArray());
        var down = new EventCursor(traces[receiver].Where(e => e.Step == n).ToArray());
        int drained = plan.Reconnect ? Reconnect(step, up) : 0;
        if (plan.Raw)
        {
            Require(down.Take("RAW_LEAVE").Number("barrier") == Expect(1, "RAW_LEAVE"), "缺少 RAW 切换前的断开操作");
            int barrier = Expect(1, "REJOIN", b: down.Take("OFFLINE").Seq, roster: 2);
            Require(down.Take("RAW_ONLY").Number("barrier") == barrier && (limits["A"].Features & 3) != 0 &&
                (limits["B"].Features & 3) != 0, "没有可对照的双端压缩协商");
            JoinAgain(down, "B", barrier, raw: true);
        }
        int send = Expect(n, "SEND", drained, roster: plan.Reconnect ? n * 2 + 1 : plan.Raw ? 3 :
            plan.Restart && n == 2 ? 2 : 0);
        Require(up.Take("BEGIN").Number("barrier") == send, "附件提交没有获得放行");
        var bytes = Original(step, false);
        bool multi = step.Asset == "chunks.gif";
        var (stored, _) = TransportProof.Check(up, limits[sender], bytes, multi);
        string reference = stored.Ref;
        Require(reference.EndsWith(step.Extension, StringComparison.Ordinal) && references.Add(reference),
            "附件扩展名错误或引用重复");
        string message = $"[[CICode,url={reference},name=Probe-{n}]]";
        while (up.Next == "SUGGEST") Require(up.Take("SUGGEST").Text("message") == message, "非本轮附件的聊天建议");
        var sent = up.Take("CHAT_SENT");
        var received = down.Take("CHAT_RECEIVED");
        Require(sent.Text("message") == message && received.Text("message") == message &&
                received.Text("from") == NetworkPlan.Player(sender), "附件引用、消息内容或发送者不符");
        bool fromA = sender == "A";
        int move = fromA ? Expect(n, "MOVE", sent.Seq, received.Seq) : Expect(n, "MOVE", received.Seq, sent.Seq);
        var moved = up.Take("SOURCE_MOVED");
        Require(moved.Number("barrier") == move && moved.Flag("original_missing") && moved.Hash == stored.Hash,
            "未在接收消息后移走本次源文件");
        bool offline = step.Case == "N06";
        if (offline) Require(up.Take("LEFT").Number("barrier") == move, "缺少发送者离线事件");
        if (plan.Restart && n == 1)
        {
            int open = Expect(n, "OPEN", moved.Seq);
            Require(down.Take("PERMITTED").Number("barrier") == open && down.Take("HOVER").Ref == reference,
                "中断前悬浮的引用或放行时机不符");
            var (cut, _) = TransportProof.Check(down, limits["B"], bytes, true, reference, cut: 1);
            Expect(n, "RESTART", b: cut.Seq);
            int barrier = Expect(n, "REJOIN", up.Take("OFFLINE").Seq, down.Take("OFFLINE").Seq);
            JoinAgain(up, "A", barrier);
            JoinAgain(down, "B", barrier);
            var discard = down.Take("DISCARDED");
            Require(discard.Ref == reference && discard.Number("samples") == 0 && discard.Number("disk_delta") == 0 &&
                !File.Exists(Path.Combine(proof, step.DirectoryName, "cache.bin")) &&
                !Directory.Exists(Path.Combine(proof, step.DirectoryName, "frames")), "中断下载留下预览或缓存");
            up.Finish();
            down.Finish();
            return;
        }
        up.Finish();
        VerifyDownload(step, caseId, wholeSession, down, moved, stored, bytes, offline);
    }

    private void JoinAgain(EventCursor events, string role, int barrier, bool raw = false)
    {
        var join = events.Take("JOINED");
        Require(join.Text("player") == NetworkPlan.Player(role) && join.Text("world") == session.World &&
            join.Number("barrier") == barrier, "重新入服的玩家、世界或放行顺序错误");
        limits[role] = Limits.Negotiate(events, raw);
    }

    private void VerifyDownload(Transfer step, string caseId, bool wholeSession, EventCursor down,
        WireEvent moved, WireEvent stored, byte[] bytes, bool offline)
    {
        int n = plan.Duplex ? 1 : step.Number;
        string sender = step.Sender, receiver = step.Receiver, reference = stored.Ref;
        bool fromA = sender == "A", multi = step.Asset == "chunks.gif";

        int open = Expect(n, "OPEN", fromA ? moved.Seq : 0, fromA ? 0 : moved.Seq, offline ? 2 : 0);
        Require(down.Take("PERMITTED").Number("barrier") == open, "接收端首次悬浮早于放行");
        var hover = down.Take("HOVER");
        Require(hover.Ref == reference, "首次悬浮的附件错误");
        var (_, finish) = TransportProof.Check(down, limits[receiver], bytes, multi, reference);
        var back = down.Take("HOVER");
        var cache = down.Take("CACHE");
        var ready = down.Take("PREVIEW_DONE");
        Require(back.Ref == reference && cache.Ref == reference && cache.Hash == stored.Hash && ready.Ref == reference,
            "返回悬浮、缓存或预览完成记录不符");
        down.Finish();
        Expect(n, "DONE", fromA ? 0 : ready.Seq, fromA ? ready.Seq : 0);

        string dir = Path.Combine(proof, step.DirectoryName);
        if (caseId == "N02" && caseId != plan.Through) return;
        Require(WireEvent.ReadBytes(Path.Combine(dir, "cache.bin"), 1 << 20).AsSpan().SequenceEqual(bytes),
            "接收端磁盘缓存与原始附件不同");
        if (caseId == "N03" && caseId != plan.Through) return;
        string frames = Path.Combine(dir, "frames");
        // Forward playback is assessed by N04. N05 and N06 have their own playback
        // evidence but still require the earlier exchanges, files and event timestamps.
        bool checkPlayback = wholeSession || caseId == step.Case || caseId is "N03" or "N04";
        var times = MediaFrames.Verify(frames, bytes, plan.Seed(sender), sender, step.Case, step.Number, step.Asset, checkPlayback);
        string returnHit = File.ReadLines(Path.Combine(frames, "frames.csv")).Last().Split(',')[2];
        Require(times.HitNs == hover.Time && times.FirstNs >= finish && times.LastNs <= ready.Time &&
                long.Parse(returnHit, System.Globalization.CultureInfo.InvariantCulture) == back.Time,
            "帧采样与实际悬浮、下载及预览完成的时间不符");
    }
}
