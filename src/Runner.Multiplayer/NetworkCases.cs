using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Runner.Core;
using Runner.Minecraft;
using Runner.Testing;

namespace Runner.Multiplayer;

public static class NetworkCases
{
    public static async Task RunAsync(string runtimeRoot, string releaseJar, string driverJar, Assignment task,
        string evidenceDir, string[] cases, bool eulaConfirmed, Action<string> progress, CancellationToken ct,
        bool controllerReplaysCases = false)
    {
        ct.ThrowIfCancellationRequested();
        if (!eulaConfirmed) throw new UnauthorizedAccessException("联机测试需要在本机确认 Minecraft 专服 EULA");
        var plan = new NetworkPlan(task, cases);
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(evidenceDir));
        if (Path.GetFileName(root) != task.RunId || File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint)
            || Directory.EnumerateFileSystemEntries(root).Any())
            throw new InvalidDataException("需要本次联机会话独立的空目录");

        progress($"{plan.Through} 启动回环专服");
        var server = await ServerRuntime.StartAsync(runtimeRoot, releaseJar, task.Plan.Release.Sha256,
                         root, eulaConfirmed, ct);
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var clients = new Dictionary<string, Client>();
            var proof = Path.Combine(root, "proof", "network");
            Directory.CreateDirectory(proof);
            var environment = new Dictionary<string, string>
            {
                ["CHATIMAGE_WORLD"] = server.World,
                ["CHATIMAGE_JOIN"] = $"127.0.0.1:{server.Port}",
                ["CHATIMAGE_NODE"] = plan.Node,
                ["CHATIMAGE_LEASE"] = plan.Lease,
                ["CHATIMAGE_SUITE"] = plan.Through,
                ["CHATIMAGE_RECONNECT"] = plan.Reconnect ? "1" : "0"
            };
            var coordinator = new Coordinator(plan, proof, clients, () => server.Check(),
                (players, token) => server.WaitPlayersAsync(players, token), ct);
            try
            {
                // Finish A's remote handshake before B starts its resource reload.
                foreach (string role in new[] { "A", "B" })
                {
                    progress($"{plan.Through} 等待玩家 {role} 入服并协商 V2");
                    var folder = Path.Combine(root, role, task.RunId);
                    Directory.CreateDirectory(Path.Combine(folder, "commands"));
                    Directory.CreateDirectory(Path.Combine(folder, "input"));
                    var game = ForgeRuntime.LaunchAsync(runtimeRoot, releaseJar, driverJar, task.Plan.Release.Sha256,
                        folder, lifetime.Token, task.Plan.Driver.Sha256, "network-" + role, "", environment);
                    clients.Add(role, new Client(role, folder, game));
                    await coordinator.JoinAsync(clients[role]);
                }

                progress("N01 核对双端在线名单与双向聊天");
                await coordinator.LoginAsync();
                if (plan.Duplex)
                {
                    progress("R02 同名 GIF 双向并发上传与交叉下载");
                    await coordinator.DuplexAsync();
                }
                else foreach (var step in plan.Steps)
                {
                    progress($"{step.Case} 第 {step.Number} 步 {step.Sender} → {step.Receiver} {step.Asset}");
                    if (plan.Raw) await coordinator.RawReconnectAsync();
                    if (plan.Restart && step.Number == 1)
                    {
                        await coordinator.TransferAsync(step, cutDownload: true);
                        progress("R05 首片下载后重启同一专服并重新登录");
                        server = await server.RestartNetworkAsync(ct);
                        await coordinator.RecoverServerAsync();
                    }
                    else await coordinator.TransferAsync(step);
                }
                progress($"{plan.Through} 等待两端退出并正常停服");
                await coordinator.StopAsync(server.World, server.Port);
            }
            finally
            {
                // Only these launch tasks own the processes. Drain both before the
                // server is disposed, preserving the original exception on failure.
                lifetime.Cancel();
                foreach (var client in clients.Values)
                {
                    try { await client.Game; }
                    catch when (lifetime.IsCancellationRequested) { }
                }
                if (!File.Exists(Path.Combine(proof, "session.json")))
                    coordinator.SavePartial();
            }
        }
        finally { await server.DisposeAsync(); }
        ct.ThrowIfCancellationRequested();
        progress($"{plan.Through} 复核客户端、专服、传输与游戏帧");
        try { Verify(root, task, cases); }
        catch (InvalidDataException failure) when (controllerReplaysCases)
        {
            // Both processes and the server already exited. Keep the original evidence
            // for per-case review rather than reporting a fictitious process failure.
            progress($"整组证据复核失败，主节点将逐项复核。{failure.Message}");
        }
    }

    public static void Verify(string evidenceDir, Assignment task, string[] cases) =>
        Review(evidenceDir, task, cases, cases is { Length: > 0 } ? cases[^1] : "", wholeSession: true);

    public static void VerifyCase(string evidenceDir, Assignment task, string[] cases, string caseId) =>
        Review(evidenceDir, task, cases, caseId, wholeSession: false);

    private static void Review(string evidenceDir, Assignment task, string[] cases, string caseId, bool wholeSession)
    {
        try
        {
            var plan = new NetworkPlan(task, cases);
            if (!cases.Contains(caseId)) throw new InvalidDataException("用例不在本次联机会话中");
            NetworkEvidence.CheckPaths(evidenceDir);
            ServerRuntime.Verify(evidenceDir, task.Plan.Release.Sha256, cases);
            NetworkEvidence.Replay(evidenceDir, plan, caseId, wholeSession);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or ArgumentException
            or KeyNotFoundException or FormatException or OverflowException or IndexOutOfRangeException
            or NullReferenceException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("联机证据缺失、格式错误或不可读", ex);
        }
    }
}

internal sealed class Client(string role, string folder, Task<int> game)
{
    public string Role => role;
    public Task<int> Game => game;
    private int commands;
    public string PathOf(string file) => Path.Combine(folder, file);
    private string Trace => PathOf("events.jsonl");
    public WireEvent[] Events() => WireEvent.Read(Trace, live: true);

    public void Check()
    {
        if (File.Exists(PathOf("error.txt"))) throw new InvalidDataException($"玩家 {role} 的联机驱动报错");
        if (game.IsCompleted)
            throw new InvalidDataException($"玩家 {role} 提前退出，退出码 {game.GetAwaiter().GetResult()}");
    }

    public string Signal(string action, int step, int barrier)
    {
        Check();
        var name = $"{++commands}.txt";
        var command = PathOf("commands/" + name);
        var temp = Path.ChangeExtension(command, "tmp");
        File.WriteAllText(temp, $"{action} {step} {barrier}\n", Encoding.ASCII);
        File.Move(temp, command);
        return PathOf("acks/" + name);
    }

    public static bool Acknowledged(string path)
    {
        if (!File.Exists(path)) return false;
        if (File.ReadAllText(path) != "ok\n") throw new InvalidDataException("联机驱动确认内容无效");
        return true;
    }

    public ClientExit Collect(NetworkPlan plan, string proof, string ack, int stop)
    {
        var code = game.GetAwaiter().GetResult();
        if (code != 0 || File.Exists(PathOf("error.txt")) || !Acknowledged(ack))
            throw new InvalidDataException($"玩家 {role} 未正常退出");
        var markers = File.ReadLines(PathOf($"network-{role}.log"))
            .Where(line => line.Contains("CHATIMAGE_RELEASE ", StringComparison.Ordinal) ||
                           line.Contains("CHATIMAGE_LOGIN_READ ", StringComparison.Ordinal)).ToArray();
        if (markers.Length == 0 || markers[0] != plan.Release || markers.Skip(1).Any(m => m != $"CHATIMAGE_LOGIN_READ {role}"))
            throw new InvalidDataException($"玩家 {role} 加载的成品或登录记录异常");
        var events = WireEvent.Read(Trace);
        File.WriteAllLines(Path.Combine(proof, role + ".jsonl"), events.Select(e => e.Json.GetRawText()));
        return new ClientExit(role, markers[0], markers.Length - 1, commands, stop, code, events.Length);
    }
}

internal sealed class Coordinator(NetworkPlan plan, string proof, Dictionary<string, Client> clients,
    Action checkServer, Func<string[], CancellationToken, Task> waitPlayers, CancellationToken ct)
{
    private readonly List<Barrier> controls = [];
    private int step, roster;
    private Client A => clients["A"];
    private Client B => clients["B"];

    private int Signal(string action, int a = 0, int b = 0, bool players = false)
    {
        controls.Add(new Barrier(controls.Count + 1, step, action, a, b, players ? roster : 0));
        return controls.Count;
    }

    private void Check()
    {
        ct.ThrowIfCancellationRequested();
        checkServer();
        foreach (var player in clients.Values) player.Check();
    }

    private async Task WaitAsync(string operation, Func<bool> ready, int seconds)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed.TotalSeconds < seconds)
        {
            Check();
            if (ready()) return;
            await Task.Delay(50, ct);
        }
        throw new TimeoutException($"{plan.Through} 第 {step} 步等待 {operation} 超时");
    }

    private async Task ActionAsync(Client player, string action, int barrier = 0)
    {
        string ack = player.Signal(action, step, barrier);
        await WaitAsync($"{player.Role} {action}", () => Client.Acknowledged(ack), 90);
    }

    private async Task<int> EventAsync(Client player, string kind, int seconds = 60)
    {
        int seq = 0;
        await WaitAsync($"{player.Role} {kind}", () =>
        {
            var rows = player.Events().Where(e => e.Step == step && e.Kind == kind).ToArray();
            if (rows.Length > 1) throw new InvalidDataException($"{player.Role} 重复报告 {kind}");
            if (rows.Length == 1) seq = rows[0].Seq;
            return seq > 0;
        }, seconds);
        return seq;
    }

    private async Task RosterAsync(bool both, string single = "ChatImageB")
    {
        Check();
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var response = waitPlayers(both ? ["ChatImageA", "ChatImageB"] : [single], waiting.Token);
        if (await Task.WhenAny(response, A.Game, B.Game) != response)
        {
            // An exited client cannot satisfy the pending roster. End this list
            // request before the supervisor starts sending shutdown commands.
            waiting.Cancel();
            try { await response; }
            catch (OperationCanceledException) when (waiting.IsCancellationRequested) { }
        }
        else await response;
        Check();
        roster++;
    }

    public async Task JoinAsync(Client player)
    {
        await EventAsync(player, "JOINED", 180);
        await EventAsync(player, "WELCOME", 35);
    }

    public async Task LoginAsync()
    {
        await RosterAsync(true);
        await ActionAsync(A, "TEXT");
        await ActionAsync(B, "TEXT");
        await EventAsync(A, "TEXT_RECEIVED");
        await EventAsync(B, "TEXT_RECEIVED");
        Signal("READY", A.Events()[^1].Seq, B.Events()[^1].Seq, true);
    }

    private async Task<int> InterruptAsync(string destination)
    {
        var cut = A.PathOf($"input/{step}-cut.gif");
        var bytes = MediaFrames.Generate(plan.Seed("A"), "A", "R01-cut", step, "chunks.gif");
        File.WriteAllBytes(cut, bytes);
        await ActionAsync(A, "INTERRUPT", Signal("INTERRUPT"));
        int left = await EventAsync(A, "DISCONNECTED");
        CollectBytes(cut, destination, "interrupted.bin", bytes);
        var breakpoint = WireEvent.Breakpoint(A.PathOf($"break-{step}.json"));
        File.WriteAllText(Path.Combine(destination, "breakpoint.json"), breakpoint.Json.GetRawText());
        await RosterAsync(false);
        await ActionAsync(A, "RESUME", Signal("RESUME", left, players: true));
        int drained = await EventAsync(A, "DRAINED");
        await RosterAsync(true);
        if (A.Events().Any(e => e.Step == step && (e.Kind == "CHAT_SENT" || e.Kind == "DRAINED" && !e.Flag("draft_unchanged"))))
            throw new InvalidDataException("断开的旧上传提交了消息或修改了草稿");
        return drained;
    }

    public async Task RawReconnectAsync()
    {
        step = 1;
        await ActionAsync(B, "RAW_LEAVE", Signal("RAW_LEAVE"));
        int left = await EventAsync(B, "OFFLINE");
        await RosterAsync(false, "ChatImageA");
        await ActionAsync(B, "REJOIN", Signal("REJOIN", b: left, players: true));
        await EventAsync(B, "WELCOME");
        await RosterAsync(true);
    }

    public async Task RecoverServerAsync()
    {
        int a = await EventAsync(A, "OFFLINE");
        int b = await EventAsync(B, "OFFLINE");
        int ready = Signal("REJOIN", a, b);
        await ActionAsync(A, "REJOIN", ready);
        await ActionAsync(B, "REJOIN", ready);
        await EventAsync(A, "WELCOME");
        await EventAsync(B, "DISCARDED");
        await RosterAsync(true);
    }

    public async Task DuplexAsync()
    {
        step = 1;
        var originals = new Dictionary<string, byte[]>();
        foreach (var transfer in plan.Steps)
        {
            var sender = clients[transfer.Sender];
            var bytes = MediaFrames.Generate(plan.Seed(sender.Role), sender.Role, transfer.Case, transfer.Number, transfer.Asset);
            originals.Add(sender.Role, bytes);
            File.WriteAllBytes(sender.PathOf("input/shared.gif"), bytes);
        }
        int start = Signal("DUAL");
        await Task.WhenAll(ActionAsync(A, "DUAL", start), ActionAsync(B, "DUAL", start));
        int a = await EventAsync(A, "ACCEPT_HELD"), b = await EventAsync(B, "ACCEPT_HELD");
        int unlock = Signal("UNLOCK", a, b);
        await Task.WhenAll(ActionAsync(A, "UNLOCK", unlock), ActionAsync(B, "UNLOCK", unlock));
        foreach (var transfer in plan.Steps)
        {
            var sender = clients[transfer.Sender];
            var receiver = clients[transfer.Receiver];
            int sent = await EventAsync(sender, "CHAT_SENT");
            int received = await EventAsync(receiver, "CHAT_RECEIVED");
            int move = sender == A ? Signal("MOVE", sent, received) : Signal("MOVE", received, sent);
            await ActionAsync(sender, "MOVE", move);
            if (File.Exists(sender.PathOf("input/shared.gif"))) throw new InvalidDataException("同名源文件未移走");
            var dest = Directory.CreateDirectory(Path.Combine(proof, transfer.DirectoryName)).FullName;
            CollectBytes(sender.PathOf("moved/1.bin"), dest, "source.bin", originals[sender.Role]);
        }
        foreach (var transfer in plan.Steps)
        {
            var sender = clients[transfer.Sender];
            var receiver = clients[transfer.Receiver];
            int moved = await EventAsync(sender, "SOURCE_MOVED");
            await PreviewAsync(sender, receiver, moved, Path.Combine(proof, transfer.DirectoryName),
                originals[sender.Role], false, false);
        }
    }

    public async Task TransferAsync(Transfer transfer, bool cutDownload = false)
    {
        step = transfer.Number;
        var sender = clients[transfer.Sender];
        var receiver = clients[transfer.Receiver];
        var destination = Directory.CreateDirectory(Path.Combine(proof, transfer.DirectoryName)).FullName;
        var original = sender.PathOf($"input/{step}{transfer.Extension}");
        byte[] bytes = MediaFrames.Generate(plan.Seed(sender.Role), sender.Role, transfer.Case, step, transfer.Asset);
        File.WriteAllBytes(original, bytes);
        int drained = plan.Reconnect ? await InterruptAsync(destination) : 0;
        await ActionAsync(receiver, "ARM");
        await ActionAsync(sender, "SEND", Signal("SEND", drained,
            players: plan.Reconnect || plan.Raw || plan.Restart && step == 2));
        int sent = await EventAsync(sender, "CHAT_SENT");
        int received = await EventAsync(receiver, "CHAT_RECEIVED");
        int move = sender == A ? Signal("MOVE", sent, received) : Signal("MOVE", received, sent);
        await ActionAsync(sender, "MOVE", move);
        int moved = await EventAsync(sender, "SOURCE_MOVED");
        if (File.Exists(original)) throw new InvalidDataException("发送端原文件尚未移走");
        CollectBytes(sender.PathOf($"moved/{step}.bin"), destination, "source.bin", bytes);

        bool offline = transfer.Case == "N06";
        if (offline)
        {
            await EventAsync(sender, "LEFT");
            await RosterAsync(false);
        }
        await PreviewAsync(sender, receiver, moved, destination, bytes, offline, cutDownload);
    }

    private async Task PreviewAsync(Client sender, Client receiver, int moved, string destination,
        byte[] bytes, bool offline, bool cutDownload)
    {
        if (receiver.Events().Any(e => e.Step == step && e.Kind == "GET"))
            throw new InvalidDataException("首次悬浮放行前已请求附件");
        int open = Signal("OPEN", sender == A ? moved : 0, sender == B ? moved : 0, offline);
        if (cutDownload)
        {
            await ActionAsync(receiver, "CUT_DOWNLOAD", open);
            int paused = await EventAsync(receiver, "DOWNLOAD_CUT");
            Signal("RESTART", b: paused);
            return;
        }
        await ActionAsync(receiver, "OPEN", open);
        int done = await EventAsync(receiver, "PREVIEW_DONE");
        Signal("DONE", receiver == A ? done : 0, receiver == B ? done : 0);
        CollectBytes(receiver.PathOf($"cache/{step}.bin"), destination, "cache.bin", bytes);
        CollectFrames(receiver.PathOf($"frames/{step}"), Path.Combine(destination, "frames"));
    }

    private static void CollectBytes(string file, string folder, string name, byte[] expected)
    {
        var bytes = WireEvent.ReadBytes(file, 1 << 20);
        if (!bytes.AsSpan().SequenceEqual(expected)) throw new InvalidDataException("客户端文件与本轮素材不一致");
        File.WriteAllBytes(Path.Combine(folder, name), bytes);
    }

    private static void CollectFrames(string source, string destination)
    {
        if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("帧目录不允许链接");
        Directory.CreateDirectory(destination);
        foreach (var path in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(path);
            if (name != "frames.csv" && !Regex.IsMatch(name, @"\A(?:(?:gif|chunks)-)?(?:[0-9]{3}|away|return|chart)\.png\z"))
                throw new InvalidDataException("出现未登记的联机截图");
            var data = WireEvent.ReadBytes(path, 4 << 20);
            if (name == "frames.csv" && !Regex.IsMatch(Encoding.UTF8.GetString(data), @"\A[a-z0-9.,\r\n-]+\z"))
                throw new InvalidDataException("联机帧记录含未知内容");
            File.WriteAllBytes(Path.Combine(destination, name), data);
        }
    }

    public async Task StopAsync(string world, int port)
    {
        Check();
        step++;
        int stop = Signal("STOP_CLIENTS");
        string ackA = A.Signal("STOP", step, stop), ackB = B.Signal("STOP", step, stop);
        await Task.WhenAll(A.Game, B.Game).WaitAsync(TimeSpan.FromSeconds(60), ct);
        var a = A.Collect(plan, proof, ackA, stop);
        var b = B.Collect(plan, proof, ackB, stop);
        checkServer();
        Signal("STOP_SERVER", a.Events + 1, b.Events + 1);
        var session = new Session(plan.Lease, plan.Through, world, port, controls.ToArray(), [a, b]);
        File.WriteAllText(Path.Combine(proof, "session.json"), Protocol.Encode(session));
    }

    // Failure diagnostics use a separate name and can never satisfy the exit checks.
    public void SavePartial()
    {
        try
        {
            File.WriteAllText(Path.Combine(proof, "partial.json"), Protocol.Encode(new { plan.Lease, plan.Through, step, controls }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        foreach (var player in clients.Values)
        {
            try
            {
                var rows = player.Events();
                if (rows.Length > 0)
                    File.WriteAllLines(Path.Combine(proof, player.Role + ".jsonl"), rows.Select(e => e.Json.GetRawText()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                // Keep malformed logs on the worker. A failed export must not hide the test failure.
            }
        }
    }
}
