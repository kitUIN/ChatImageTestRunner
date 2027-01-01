using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Runner.Core;
using Runner.Minecraft;
using Runner.Testing;

namespace Runner.Multiplayer;

public static partial class FaultCases
{
    private static bool Reference(string value) => Regex.IsMatch(value, @"\Aci://[0-9a-f]{32}\.png\z");
    private static bool Url(string value) => Regex.IsMatch(value, @"\Ahttp://127\.0\.0\.1:[1-9][0-9]{0,4}/[a-f0-9]{8}-chart\.png\z")
        && Uri.TryCreate(value, UriKind.Absolute, out _);

    // Only the test URL and the fault observer's small, typed event vocabulary extend
    // the ordinary protocol trace. Reject paths and arbitrary chat before archiving.
    internal static WireEvent[] Trace(string path, bool live, string? http)
    {
        if (live && !File.Exists(path)) return [];
        byte[] raw = WireEvent.ReadBytes(path, 2 << 20, live);
        List<WireEvent> events = [];
        int offset = 0;
        while (Array.IndexOf(raw, (byte)'\n', offset) is var end && end >= 0)
        {
            Require(end - offset <= 4096 && events.Count < 4096, "异常用例事件过大");
            var row = new WireEvent(JsonElement.Parse(raw.AsSpan(offset, end - offset),
                new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 3 }));
            offset = end + 1;
            string? fields = row.Kind switch
            {
                "WRITE_BLOCKED" => "memory texture disk marker",
                "WRITE_RESTORED" => "original marker",
                "EVICTED" => "ref retained",
                "UNAVAILABLE" => "sha256 ref",
                "UNEXPECTED" => "transfer_id frame code",
                "STOP" => "barrier",
                "LOCAL_SUBMIT" => "bytes sha256 length",
                "LOCAL_REFUSED" => "length notices sha256",
                "CACHE" => "ref sha256 files",
                "COLD" or "HOVER" => "ref",
                "PERMITTED" => "operation barrier ref",
                "PREVIEW" => "ref texture",
                "CHAT_SENT" or "CHAT_RECEIVED" or "SUGGEST" when row.Text("message").Contains("http://")
                    => row.Kind == "CHAT_RECEIVED" ? "message from" : "message",
                "SOURCE_MOVED" => "sha256 original_missing",
                _ => null
            };
            if (fields == null) row.Validate(false);
            else
            {
                var pending = ("endpoint session_id case_id step generation seq monotonic_ns type " + fields)
                    .Split(' ').ToHashSet(StringComparer.Ordinal);
                foreach (var property in row.Json.EnumerateObject())
                {
                    string key = property.Name;
                    Require(pending.Remove(key), "未知的异常事件字段");
                    bool valid = key switch
                    {
                        "ref" => Reference(row.Ref) || Url(row.Ref) && (http == null || row.Ref == http),
                        "retained" => Reference(row.Text(key)),
                        "message" => Regex.IsMatch(row.Text(key),
                            @"\A\[\[CICode,url=http://127\.0\.0\.1:[1-9][0-9]{0,4}/[a-f0-9]{8}-chart\.png,name=Probe-1\]\]\z")
                            && (http == null || row.Text(key) == $"[[CICode,url={http},name=Probe-1]]"),
                        "from" or "transfer_id" => Regex.IsMatch(row.Text(key), @"\A[0-9a-f]{32}\z"),
                        "sha256" or "marker" => Protocol.IsSha(row.Text(key)),
                        "type" or "endpoint" or "session_id" or "case_id" or "operation" =>
                            Regex.IsMatch(row.Text(key), @"\A[a-zA-Z0-9_-]{1,64}\z"),
                        "texture" when row.Kind == "WRITE_BLOCKED" => property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out _),
                        "texture" => property.Value.ValueKind == JsonValueKind.String && Regex.IsMatch(row.Text(key), @"\A[a-z0-9_.-]+:[a-z0-9_/.-]{1,128}\z"),
                        "original" or "original_missing" => property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                        "monotonic_ns" => row.Time >= 0,
                        _ => property.Value.TryGetInt32(out _)
                    };
                    Require(valid, "异常用例参数非法或含非测试消息");
                }
                Require(pending.Count == 0, "异常用例证据缺失字段");
            }
            events.Add(row);
        }
        Require(live || offset == raw.Length && events.Count > 0, "联机事件不完整");
        return events.ToArray();
    }

    public static void Verify(string evidenceDir, Assignment task, string[] cases) =>
        VerifyCase(evidenceDir, task, cases, cases.Single());

    public static void VerifyCase(string evidenceDir, Assignment task, string[] cases, string caseId)
    {
        try
        {
            var plan = Validate(task, cases);
            Require(caseId == plan.Id && Path.GetFileName(Path.TrimEndingDirectorySeparator(evidenceDir)) == task.RunId,
                "运行编号或异常用例不符");
            NetworkEvidence.CheckPaths(evidenceDir);
            var server = ServerRuntime.VerifyFault(evidenceDir, task.Plan.Release.Sha256, caseId);
            string proof = Path.Combine(evidenceDir, "proof", "fault");
            var session = JsonSerializer.Deserialize<Session>(WireEvent.ReadBytes(Path.Combine(proof, "session.json"), 65536),
                Protocol.Json) ?? throw new InvalidDataException("异常用例缺少会话记录");
            Require(session.Lease == plan.Lease && session.Through == caseId && session.World == server.World &&
                session.Port == server.Port && session.Exits.Length == 2, "异常会话与租约、世界或端口不符");
            var replay = new FaultReplay(plan, session, proof);
            replay.Check(server.Messages);
        }
        catch (Exception e) when (e is IOException or JsonException or ArgumentException or InvalidOperationException
            or KeyNotFoundException or OverflowException or FormatException or NullReferenceException
            or IndexOutOfRangeException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("异常联机证据缺失、损坏或不匹配", e);
        }
    }

    internal static void CheckExpiry(JsonElement data, string run, IReadOnlyList<string> refs, IReadOnlyList<string> hashes)
    {
        long before = data.GetProperty("before").GetInt64(), after = data.GetProperty("after").GetInt64();
        var entries = data.GetProperty("entries").EnumerateArray().ToArray();
        const long ttl = 86_400_000;
        Require(data.GetProperty("ttl").GetInt32() == 86400 && data.GetProperty("run").GetString() == run &&
            before >= 0 && before < long.MaxValue - ttl && after == before + ttl + 1 && entries.Length == 2,
            "服务端清理时间、保留期或本轮编号不符");
        for (int i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            long created = entry.GetProperty("created").GetInt64();
            Require(created >= 0 && created <= before && before - created < ttl && after - created >= ttl &&
                entry.GetProperty("absent").GetBoolean() && entry.GetProperty("ref").GetString() == refs[i] &&
                entry.GetProperty("sha256").GetString() == hashes[i], "专服未清理本次已到期的附件");
        }
    }

    private sealed class FaultReplay(Plan plan, Session session, string proof)
    {
        private readonly Dictionary<string, WireEvent[]> traces = [];
        private readonly Dictionary<string, Limits> limits = [];
        private readonly List<string> references = [], textures = [], hashes = [];
        private readonly HashSet<string> transfers = [];
        private int control;

        private int Gate(string action, int step)
        {
            Require(control < session.Controls.Length, "缺少异常用例放行记录");
            var row = session.Controls[control++];
            Require(row.Step == step && row.Seq == control && row.Action == action && row.Roster == 0 &&
                row.A >= 0 && row.B >= 0 && row.A < traces["A"].Length && row.B < traces["B"].Length &&
                (control == 1 || row.A >= session.Controls[control - 2].A && row.B >= session.Controls[control - 2].B),
                "异常用例动作乱序或引用了错误的事件");
            return control;
        }

        private void Read(string role, string other, ClientExit exit)
        {
            var rows = Trace(Path.Combine(proof, role, "events.jsonl"), false, null);
            traces[role] = rows;
            Require(exit.Role == role && exit.Release == plan.Release && exit.Code == 0 && rows.Length == exit.Events &&
                exit.LoginReads is 0 or 1 && exit.Stop == session.Controls.Length &&
                exit.Commands == session.Controls.Count(c => c.Action.StartsWith(role + "-", StringComparison.Ordinal)) + 1,
                "客户端加载或退出证据不符");
            int n = 0, seq = 0;
            long time = 0;
            foreach (var row in rows)
            {
                Require(row.Seq == ++seq && row.Number("generation") == 1 && row.Time >= time &&
                    row.Step >= n && row.Step <= n + 1 && row.Step <= plan.Count &&
                    row.Text("case_id") == (row.Step == 0 ? "N01" : plan.Id) &&
                    row.Text("session_id") == plan.Run && row.Text("endpoint") == role, "客户端事件顺序或身份不符");
                n = row.Step;
                time = row.Time;
                if (row.Kind is "GET" or "PUT") Require(transfers.Add(row.Id), "重复的传输编号");
            }
            var start = new EventCursor(rows.TakeWhile(x => x.Step == 0).ToArray());
            var loaded = start.Take("LOADED");
            var joined = start.Take("JOINED");
            Require(loaded.Text("node") == plan.Node && loaded.Text("lease_id") == plan.Lease &&
                loaded.Text("jar_sha256") == plan.Task.Plan.Release.Sha256 && loaded.Text("runtime_mc") == "1.20.1" &&
                joined.Text("world") == session.World && joined.Text("player") == NetworkPlan.Player(role), "加载成品或玩家信息不符");
            if (!plan.Empty) limits[role] = Limits.Negotiate(start);
            var first = start.Take(start.Next == "TEXT_SENT" ? "TEXT_SENT" : "TEXT_RECEIVED");
            var second = start.Take(first.Kind == "TEXT_SENT" ? "TEXT_RECEIVED" : "TEXT_SENT");
            var sent = first.Kind == "TEXT_SENT" ? first : second;
            var received = first.Kind == "TEXT_RECEIVED" ? first : second;
            Require(sent.Text("message") == $"ci-{plan.Run}-{role}" && received.Text("message") == $"ci-{plan.Run}-{other}"
                && received.Text("from") == NetworkPlan.Player(other), "普通聊天未按身份双向送达");
            start.Finish();
        }

        private void Screenshot(string role, string name, string digest)
        {
            byte[] bytes = WireEvent.ReadBytes(Path.Combine(proof, role, name + ".png"), 2 << 20);
            MediaFrames.VerifyFaultNotice(bytes, digest);
        }

        private void Preview(EventCursor down, string action, int step, int index)
        {
            string reference = references[index - 1];
            var permit = down.Take("PERMITTED");
            int barrier = Gate("B-" + action, step);
            Require(permit.Number("barrier") == barrier && permit.Ref == reference && permit.Text("operation") == action &&
                session.Controls[barrier - 1].B == permit.Seq - 1, "悬浮放行的时机或引用错误");
            var hover = down.Take("HOVER");
            Require(hover.Ref == reference, "悬浮命中错误");
            if (action == "EXPIRED")
            {
                var get = down.Take("GET");
                var error = down.Take("UNEXPECTED");
                var missing = down.Take("UNAVAILABLE");
                Require(get.Ref == reference && error.Id == get.Id && error.Number("frame") == 0x31 &&
                    error.Number("code") == 5 && missing.Ref == reference, "首次悬浮过期引用未得到 UNAVAILABLE");
                Screenshot("B", "expired", missing.Hash);
                return;
            }
            var source = plan.Source(index);
            long finish = 0;
            if (action == "OPEN" && !plan.Empty)
                finish = TransportProof.Check(down, limits["B"], source, false, reference).Finished;
            var back = down.Take("HOVER");
            Require(back.Ref == reference, "再次悬浮命中了其他图片");
            if (action == "OPEN")
            {
                if (plan.Id == "R07" && index == 1)
                {
                    var restored = down.Take("WRITE_RESTORED");
                    var marker = WireEvent.ReadBytes(Path.Combine(proof, "B", "blocked.bin"), 128);
                    Require(marker.AsSpan().SequenceEqual(Encoding.UTF8.GetBytes(plan.Run)) &&
                        restored.Text("marker") == Protocol.Hash(marker) && !restored.Flag("original") &&
                        !File.Exists(Path.Combine(proof, "B", "cache-1.bin")), "未证实写入故障和无副本状态");
                }
                else
                {
                    if (plan.Id == "R07" && index == 3)
                    {
                        var evicted = down.Take("EVICTED");
                        Require(evicted.Ref == references[1] && evicted.Text("retained") == references[0], "淘汰的纹理错误");
                    }
                    var cache = down.Take("CACHE");
                    Require(cache.Ref == reference && cache.Hash == Protocol.Hash(source) &&
                        cache.Number("files") == (index == 3 ? 2 : 1) &&
                        WireEvent.ReadBytes(Path.Combine(proof, "B", $"cache-{index}.bin"), 1 << 20)
                            .AsSpan().SequenceEqual(source), "磁盘缓存内容与发送素材不一致");
                }
            }
            var preview = down.Take("PREVIEW");
            var texture = preview.Text("texture");
            Require(preview.Ref == reference, "渲染了错误的引用");
            if (action == "HOT") Require(texture == textures[0], "热缓存纹理丢失");
            else
            {
                Require(!textures.Contains(texture), "独立图片或恢复过程重用了旧纹理");
                textures.Add(texture);
            }
            string folder = Path.Combine(proof, "B", $"{action}-{index}");
            var times = MediaFrames.Verify(folder, source, plan.Seed, "A", plan.MediaCase, index, "chart.png");
            long backHit = long.Parse(File.ReadLines(Path.Combine(folder, "frames.csv")).Last().Split(',')[2],
                CultureInfo.InvariantCulture);
            Require(times.HitNs == hover.Time && times.FirstNs >= finish && backHit == back.Time && times.LastNs <= preview.Time,
                "游戏帧与传输或悬浮事件不符");
        }

        public void Check(string[] serverMessages)
        {
            Read("A", "B", session.Exits[0]);
            Read("B", "A", session.Exits[1]);
            Gate("A-TEXT", 0);
            Gate("B-TEXT", 0);
            static string Message(string role, string text) => role + "-" + Protocol.Hash(Encoding.UTF8.GetBytes(text));
            List<string> expected = [Message("A", $"ci-{plan.Run}-A"), Message("B", $"ci-{plan.Run}-B")];
            for (int n = 1; n <= plan.Count; n++)
            {
                var up = new EventCursor(traces["A"].Where(e => e.Step == n).ToArray());
                var down = new EventCursor(traces["B"].Where(e => e.Step == n).ToArray());
                Gate("B-ARM", n);
                if (plan.Id == "R07" && n == 1)
                {
                    var block = down.Take("WRITE_BLOCKED");
                    Require(block.Number("memory") == 0 && block.Number("texture") == 0 && block.Number("disk") > 0 &&
                        block.Text("marker") == Protocol.Hash(Encoding.UTF8.GetBytes(plan.Run)), "写入故障未正确设置");
                }
                Require(up.Take("BEGIN").Number("barrier") == Gate("A-SEND", n), "未按顺序提交");
                var source = plan.Source(n);
                var hash = Protocol.Hash(source);
                hashes.Add(hash);
                string reference;
                if (plan.Empty)
                {
                    reference = traces["B"].Single(r => r.Kind == "COLD").Ref;
                    Require(Url(reference) && reference.EndsWith("/" + plan.Seed + "-chart.png", StringComparison.Ordinal),
                        "降级地址并非本轮回环素材");
                }
                else
                {
                    var stored = TransportProof.Check(up, limits["A"], source, false).Terminal;
                    reference = stored.Ref;
                    Require(Reference(reference) && stored.Number("ttl_seconds") == 86400, "引用或发布保留期错误");
                }
                Require(!references.Contains(reference), "多个独立图片共用了同一引用");
                references.Add(reference);
                string message = $"[[CICode,url={reference},name=Probe-{n}]]";
                expected.Add(Message("A", message));
                while (up.Next == "SUGGEST") Require(up.Take("SUGGEST").Text("message") == message, "出现其他建议请求");
                var sent = up.Take("CHAT_SENT");
                var received = down.Take("CHAT_RECEIVED");
                Require(sent.Text("message") == message && received.Text("message") == message &&
                    received.Text("from") == NetworkPlan.Player("A"), "图片聊天内容或接收方不符");
                Gate("B-RECEIVE", n);
                Require(down.Take("COLD").Ref == reference, "缺少冷缓存断言");
                if (!plan.Empty)
                {
                    Gate("A-MOVE", n);
                    var moved = up.Take("SOURCE_MOVED");
                    Require(moved.Flag("original_missing") && moved.Hash == hash &&
                        WireEvent.ReadBytes(Path.Combine(proof, "A", $"moved-{n}.bin"), 1 << 20)
                            .AsSpan().SequenceEqual(source), "发送端没有移走本轮原始图片");
                }
                if (plan.Id == "R06" && n == 2)
                {
                    Gate("EXPIRE", n);
                    CheckExpiry(JsonElement.Parse(WireEvent.ReadBytes(Path.Combine(proof, "expiry.json"), 8192),
                        new JsonDocumentOptions { AllowDuplicateProperties = false }), plan.Run, references, hashes);
                    Preview(down, "HOT", n, 1);
                    Preview(down, "EXPIRED", n, 2);
                }
                else Preview(down, "OPEN", n, n);
                if (plan.Empty)
                {
                    Gate("A-LOCAL", n);
                    var local = up.Take("LOCAL_SUBMIT");
                    var refused = up.Take("LOCAL_REFUSED");
                    Require(local.Hash == hash && local.Number("bytes") == source.Length && local.Number("length") > 0 &&
                        refused.Number("length") == local.Number("length") + 1 && refused.Number("notices") == 1,
                        "无通道提交没有保留可编辑草稿或提示次数异常");
                    Screenshot("A", "notice", refused.Hash);
                }
                if (plan.Id == "R07" && n == 3)
                {
                    Preview(down, "HOT", n, 1);
                    Preview(down, "RESTORE", n, 2);
                }
                if (n == plan.Count)
                {
                    int stop = Gate("STOP", n);
                    Require(up.Take("STOP").Number("barrier") == stop && down.Take("STOP").Number("barrier") == stop,
                        "客户端未正常完成会话");
                }
                up.Finish();
                down.Finish();
            }
            Require(control == session.Controls.Length && serverMessages.Length == expected.Count &&
                serverMessages.Take(2).Order().SequenceEqual(expected.Take(2).Order()) &&
                serverMessages.Skip(2).SequenceEqual(expected.Skip(2)), "服务端消息或控制记录不符");
        }
    }
}
