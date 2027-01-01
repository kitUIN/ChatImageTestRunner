using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Runner.Core;
using Runner.Minecraft;
using Runner.Testing;

namespace Runner.Multiplayer;

public static partial class FaultCases
{
    private sealed record Plan(Assignment Task, string Id)
    {
        internal bool Empty => Id == "R04";
        internal int Count => Empty ? 1 : 3;
        internal string Run => Task.RunId;
        internal string Release => $"CHATIMAGE_RELEASE {Run} {Task.Plan.Release.Sha256} 1.20.1 47.4.32 17";
        internal string Node => Protocol.Digest(Task.Node)[..32];
        internal string Lease => Protocol.Digest(new { Task, Id })[..32];
        internal string Seed => Empty ? Run[^8..] : Lease;
        internal string MediaCase => Empty ? "media" : Id;
        internal byte[] Source(int step) => MediaFrames.Generate(Seed, "A", MediaCase, step, "chart.png");
    }

    private static Plan Validate(Assignment task, string[] cases)
    {
        task.Validate(task.Node, ForgeRuntime.LockSha256);
        Require(task.Plan.IsNetwork && task.Plan.ServerLock == ServerRuntime.LockSha256 &&
            cases is ["R04" or "R06" or "R07"] && cases.SequenceEqual(task.Plan.Cases),
            "异常用例需要独立联机会话和本轮服务端锁");
        return new(task, cases[0]);
    }

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidDataException(reason);
    }

    public static async Task RunAsync(string runtimeRoot, string releaseJar, string driverJar, Assignment task,
        string evidenceDir, string[] cases, bool eulaConfirmed, Action<string> progress, CancellationToken ct,
        bool controllerReplaysCases = false)
    {
        ct.ThrowIfCancellationRequested();
        if (!eulaConfirmed) throw new UnauthorizedAccessException("联机测试需要在本机确认 Minecraft 专服 EULA");
        var plan = Validate(task, cases);
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(evidenceDir));
        Require(Path.GetFileName(root) == plan.Run && !File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)
            && !Directory.EnumerateFileSystemEntries(root).Any(), "异常联机用例需要新的隔离目录");

        progress($"{plan.Id} 启动回环专服");
        await using var http = plan.Empty ? await ClientCases.PrepareAsync(root, ["media"], ct) : null;
        var url = http == null ? "" : http.Url + "chart.png";
        await using (var server = await ServerRuntime.StartFaultAsync(runtimeRoot, releaseJar, task.Plan.Release.Sha256,
                         driverJar, task.Plan.Driver.Sha256, root, plan.Id, eulaConfirmed, ct))
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var proof = Directory.CreateDirectory(Path.Combine(root, "proof", "fault")).FullName;
            var clients = new List<Client>();
            var controls = new List<Barrier>();
            var environment = new Dictionary<string, string>
            {
                ["CHATIMAGE_WORLD"] = server.World, ["CHATIMAGE_JOIN"] = $"127.0.0.1:{server.Port}",
                ["CHATIMAGE_NODE"] = plan.Node, ["CHATIMAGE_LEASE"] = plan.Lease,
                ["CHATIMAGE_SUITE"] = plan.Id, ["CHATIMAGE_RECONNECT"] = "0"
            };
            WireEvent[] Read(Client player) => Trace(player.PathOf("events.jsonl"), true, url);
            async Task Wait(string label, Func<bool> ready, int seconds = 65)
            {
                var watch = Stopwatch.StartNew();
                while (watch.Elapsed.TotalSeconds < seconds)
                {
                    ct.ThrowIfCancellationRequested();
                    server.Check();
                    foreach (var client in clients) client.Check();
                    if (ready()) return;
                    await Task.Delay(50, ct);
                }
                throw new TimeoutException($"{plan.Id} 等待 {label} 超时");
            }

            try
            {
                foreach (string role in new[] { "A", "B" })
                {
                    progress($"{plan.Id} 等待客户端 {role} 登录");
                    var dir = Path.Combine(root, role, plan.Run);
                    Directory.CreateDirectory(Path.Combine(dir, "commands"));
                    Directory.CreateDirectory(Path.Combine(dir, "input"));
                    var game = ForgeRuntime.LaunchAsync(runtimeRoot, releaseJar, driverJar, task.Plan.Release.Sha256,
                        dir, lifetime.Token, task.Plan.Driver.Sha256, "network-" + role, url, environment);
                    var player = new Client(role, dir, game);
                    clients.Add(player);
                    await Wait($"{role} 入服", () => Read(player).Any(e => e.Kind == (plan.Empty ? "JOINED" : "WELCOME")), 210);
                }
                var a = clients[0];
                var b = clients[1];
                await server.WaitPlayersAsync(["ChatImageA", "ChatImageB"], ct);

                int Gate(string action, int n)
                {
                    controls.Add(new(controls.Count + 1, n, action, Read(a).Length, Read(b).Length));
                    return controls.Count;
                }
                async Task Act(Client player, string action, int n)
                {
                    string ack = player.Signal(action, n, Gate(player.Role + "-" + action, n));
                    await Wait(player.Role + "-" + action, () => Client.Acknowledged(ack));
                }

                await Act(a, "TEXT", 0);
                await Act(b, "TEXT", 0);
                await Wait("双向聊天", () => clients.All(p => Read(p).Any(e => e.Kind == "TEXT_RECEIVED")));
                for (int n = 1; n <= plan.Count; n++)
                {
                    progress($"{plan.Id} 发送、检查第 {n} 张图片");
                    File.WriteAllBytes(a.PathOf($"input/{n}.png"), plan.Source(n));
                    await Act(b, "ARM", n);
                    await Act(a, "SEND", n);
                    await Wait("接收聊天", () => Read(b).Any(e => e.Step == n && e.Kind == "CHAT_RECEIVED"));
                    await Act(b, "RECEIVE", n);
                    if (!plan.Empty) await Act(a, "MOVE", n);
                    if (plan.Id == "R06" && n == 2)
                    {
                        progress("R06 等待专服执行真实的附件过期清理");
                        var references = Read(a).Where(e => e.Kind == "STORED").Select(e => e.Ref).ToArray();
                        Require(references.Length == 2 && references.All(Reference), "缺少两份存储确认");
                        var folder = Path.Combine(root, "server");
                        string request = Path.Combine(folder, "ci-expire.txt");
                        string response = Path.Combine(folder, "ci-expired.json");
                        Gate("EXPIRE", n);
                        File.WriteAllLines(request + ".tmp", references);
                        File.Move(request + ".tmp", request);
                        await Wait("专服清理记录", () =>
                        {
                            if (File.Exists(Path.Combine(folder, "ci-expire.error")))
                                throw new InvalidDataException("专服时钟测试驱动无法验证附件过期");
                            return File.Exists(response);
                        });
                        File.WriteAllBytes(Path.Combine(proof, "expiry.json"), WireEvent.ReadBytes(response, 8192));
                        await Act(b, "HOT", n);
                        await Act(b, "EXPIRED", n);
                    }
                    else await Act(b, "OPEN", n);
                }
                if (plan.Empty) await Act(a, "LOCAL", 1);
                if (plan.Id == "R07")
                {
                    await Act(b, "HOT", 3);
                    await Act(b, "RESTORE", 3);
                }
                int stop = Gate("STOP", plan.Count);
                var acks = clients.Select(p => p.Signal("STOP", plan.Count, stop)).ToArray();
                await Task.WhenAll(clients.Select(p => p.Game)).WaitAsync(TimeSpan.FromSeconds(80), ct);
                var exits = new List<ClientExit>();
                for (int i = 0; i < clients.Count; i++)
                {
                    Client player = clients[i];
                    var markers = File.ReadLines(player.PathOf($"network-{player.Role}.log"))
                        .Where(line => line.Contains("CHATIMAGE_RELEASE ") || line.Contains("CHATIMAGE_LOGIN_READ ")).ToArray();
                    Require(markers.Length is 1 or 2 && markers[0] == plan.Release &&
                        markers.Skip(1).All(m => m == "CHATIMAGE_LOGIN_READ " + player.Role) &&
                        await player.Game == 0 && Client.Acknowledged(acks[i]) && !File.Exists(player.PathOf("error.txt")),
                        "客户端版本、登录或退出错误");
                    exits.Add(new(player.Role, markers[0], markers.Length - 1,
                        controls.Count(c => c.Action.StartsWith(player.Role + "-", StringComparison.Ordinal)) + 1,
                        stop, 0, Trace(player.PathOf("events.jsonl"), false, url).Length));
                }
                File.WriteAllText(Path.Combine(proof, "session.json"),
                    Protocol.Encode(new Session(plan.Lease, plan.Id, server.World, server.Port, controls.ToArray(), exits.ToArray())));
            }
            finally
            {
                await lifetime.CancelAsync();
                foreach (var player in clients)
                {
                    try { await player.Game; }
                    catch when (lifetime.IsCancellationRequested) { }
                    Collect(player, proof, url);
                }
            }
        }
        progress($"{plan.Id} 核对专服和客户端消息、附件事件和画面");
        try { Verify(root, task, cases); }
        catch (InvalidDataException failure) when (controllerReplaysCases)
        {
            progress($"归档证据异常，主节点将复核。{failure.Message}");
        }
    }

    private static void Collect(Client client, string proof, string http)
    {
        string dest = Directory.CreateDirectory(Path.Combine(proof, client.Role)).FullName;
        var trace = Trace(client.PathOf("events.jsonl"), true, http);
        File.WriteAllLines(Path.Combine(dest, "events.jsonl"), trace.Select(e => e.Json.GetRawText()));
        void Copy(string name)
        {
            var path = client.PathOf(name);
            if (!File.Exists(path)) return;
            var target = Path.Combine(dest, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, WireEvent.ReadBytes(path, 2 << 20));
        }
        if (client.Role == "A")
        {
            Copy("notice.png");
            for (int i = 1; i <= 3; i++) Copy($"moved-{i}.bin");
        }
        else
        {
            Copy("blocked.bin");
            Copy("expired.png");
            for (int i = 1; i <= 3; i++) Copy($"cache-{i}.bin");
            foreach (string name in new[] { "OPEN-1", "OPEN-2", "OPEN-3", "HOT-1", "RESTORE-2" })
                foreach (string file in new[] { "chart.png", "away.png", "return.png", "frames.csv" })
                    Copy(Path.Combine(name, file));
        }
    }
}
