using System.Text;
using System.Text.Json;
using Runner.Core;
using Runner.Minecraft;
using Runner.Multiplayer;
using Runner.Testing;
using SkiaSharp;
using Barrier = Runner.Multiplayer.Barrier;

namespace Runner.Tests;

// Test-only synthetic driver/console transcripts. They never open a port or run Java.
internal sealed partial class MultiplayerFixture : IDisposable
{
    private readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("RunnerMultiplayer-");
    public readonly Assignment Assignment;
    public readonly NetworkPlan Plan;
    public readonly string Root, Proof;
    private readonly List<ServerObservation> console = [];
    private readonly List<ServerMessage> chat = [];
    private readonly List<Barrier> controls = [];
    private const string World = "ci-world-111122223333";
    private const int Port = 25000;
    private int line, number;

    private sealed class Trace(string role, string run)
    {
        public int Generation = 1;
        public long Time = role == "A" ? 10_000 : 1_000_000_000_000;
        public Transfer? Current;
        public readonly List<string> Lines = [];

        public int Add(string kind, object data)
        {
            var row = new Dictionary<string, object>
            {
                ["endpoint"] = role, ["session_id"] = run, ["step"] = Current?.Number ?? 0,
                ["case_id"] = Current?.Case ?? "N01", ["type"] = kind, ["generation"] = Generation,
                ["seq"] = Lines.Count + 1, ["monotonic_ns"] = ++Time
            };
            foreach (var field in JsonSerializer.SerializeToElement(data).EnumerateObject()) row.Add(field.Name, field.Value);
            Lines.Add(Protocol.Encode(row));
            return Lines.Count;
        }

        public void Handshake(int features = 17)
        {
            Add("HELLO", new { features, max_chunk = 24576, max_file = 1000000 });
            Add("WELCOME", new { features, max_chunk = 24576, max_file = 2000000 });
        }

        public string Wire(byte[] bytes, string? reference = null, int cut = 0, Action<string>? onAccept = null)
        {
            var transfer_id = Guid.NewGuid().ToString("N");
            string sha256 = Protocol.Hash(bytes);
            int size = bytes.Length, chunk_size = reference == null ? 24576 : 12288;
            if (reference == null)
            {
                Add("PUT", new { transfer_id, size, sha256 });
                Add("ACCEPT", new { transfer_id, chunk_size, start = 0 });
                onAccept?.Invoke(transfer_id);
            }
            else
            {
                Add("GET", new { transfer_id, @ref = reference });
                Add("META", new { transfer_id, @ref = reference, size, sha256, chunk_size, start = 0 });
                Add("ACK", new { transfer_id, next = 0 });
            }
            int count = (size + chunk_size - 1) / chunk_size;
            for (int i = 0; i < count; i++)
            {
                var piece = bytes.AsSpan(i * chunk_size, Math.Min(chunk_size, size - i * chunk_size));
                Add("DATA", new { transfer_id, index = i, codec = 0, raw_len = piece.Length, wire_len = piece.Length,
                    sha256 = Protocol.Hash(piece) });
                if (cut == 1) return transfer_id;
            }
            Add("FIN", new { transfer_id });
            Add("ACK", new { transfer_id, next = count });
            if (reference != null) Add("RECEIVED", new { transfer_id });
            return transfer_id;
        }
    }

    private int Barrier(string name, int a = 0, int b = 0, int roster = 0)
    {
        controls.Add(new Barrier(controls.Count + 1, number, name, a, b, roster));
        return controls.Count;
    }

    private void Log(string text) => console.Add(new ServerObservation(++line, text));
    private void Say(string role, string message) => chat.Add(new ServerMessage(++line, role, Protocol.Hash(Encoding.UTF8.GetBytes(message))));
    private void Online() => Log("There are 2 of a max of 20 players online: ChatImageB, ChatImageA");
    private void Left() => Log("There are 1 of a max of 20 players online: ChatImageB");

    public MultiplayerFixture(string through)
    {
        string[] cases = through.StartsWith('R') ? [through] :
            Enumerable.Range(1, through[^1] - '0').Select(i => $"N0{i}").ToArray();
        var plan = new BootPlan(Protocol.SessionTarget, ForgeRuntime.LockSha256, new Artifact(new string('a', 64), 100),
            new Artifact(new string('b', 64), 101), new string('c', 64), string.Join(',', cases),
            ServerLock: ServerRuntime.LockSha256);
        Assignment = new Assignment(Guid.NewGuid().ToString("N"), "test-node", Protocol.RunId(), 1, plan, Protocol.Digest(plan));
        Plan = new NetworkPlan(Assignment, cases);
        Root = Path.Combine(temp.FullName, Assignment.RunId);
        Proof = Directory.CreateDirectory(Path.Combine(Root, "proof", "network")).FullName;

        Log(ServerRuntime.Java);
        Log(ServerRuntime.Forge);
        Log($"Starting Minecraft server on 127.0.0.1:{Port}");
        Log(ServerRuntime.Offline);
        Log($"Preparing level \"{World}\"");
        Log("Done (1.2s)! For help, type \"help\"");
        Log(ServerRuntime.Empty);
        Online();
        Trace Login(string role, string other)
        {
            var trace = new Trace(role, Assignment.RunId);
            trace.Add("LOADED", new { node = Plan.Node, lease_id = Plan.Lease, jar_sha256 = plan.Release.Sha256, runtime_mc = "1.20.1" });
            trace.Add("JOINED", new { world = World, player = NetworkPlan.Player(role) });
            trace.Handshake();
            var own = new { message = $"ci-{Assignment.RunId}-{role}" };
            var peer = new { message = $"ci-{Assignment.RunId}-{other}", from = NetworkPlan.Player(other) };
            if (role == "A") trace.Add("TEXT_SENT", own);
            trace.Add("TEXT_RECEIVED", peer);
            if (role == "B") trace.Add("TEXT_SENT", own);
            Say(role, own.message);
            return trace;
        }
        var a = Login("A", "B");
        var b = Login("B", "A");
        Barrier("READY", 6, 6, 1);
        if (Plan.Duplex) Duplex(a, b);
        else foreach (var transfer in Plan.Steps)
        {
            number = transfer.Number;
            a.Current = b.Current = transfer;
            if (transfer.Sender == "A") Publish(a, b, transfer);
            else Publish(b, a, transfer);
        }
        number++;
        int stop = Barrier("STOP_CLIENTS");
        Barrier("STOP_SERVER", a.Lines.Count + 1, b.Lines.Count + 1);
        int commands = 2 * number;
        var session = new Session(Plan.Lease, through, World, Port, controls.ToArray(),
            [new("A", Plan.Release, 0, commands + (Plan.Reconnect ? 4 : Plan.Duplex ? 2 : Plan.Restart ? 1 : 0), stop, 0, a.Lines.Count),
             new("B", Plan.Release, 1, commands + (Plan.Raw || Plan.Duplex ? 2 : Plan.Restart ? 1 : 0), stop, 0, b.Lines.Count)]);
        File.WriteAllText(Path.Combine(Proof, "session.json"), Protocol.Encode(session));
        File.WriteAllLines(Path.Combine(Proof, "A.jsonl"), a.Lines);
        File.WriteAllLines(Path.Combine(Proof, "B.jsonl"), b.Lines);
        Log("Stopping server");
        Log("Saving worlds");
        Log(ServerRuntime.Saved);
        var server = new ServerProof(Assignment.RunId, "network", World, Port, plan.Release.Sha256,
            ServerRuntime.LockSha256, 10, new ServerListener(10, "127.0.0.1", Port), new ServerVersion("1.20.1", 763),
            ["io.github.kituin.chatimage.ChatImage source: mods/ChatImage-release.jar",
             "io.github.kituin.chatimage.network.ChatImagePacket source: mods/ChatImage-release.jar"],
            null, null, new string('d', 64), console.ToArray(), chat.ToArray(), 0, true);
        ServerRuntime.SaveProof(Root, Plan.Restart ? server with { Chat = server.Chat[..3] } : server);
        if (Plan.Restart)
            ServerRuntime.SaveProof(Root, server with { Phase = "network-restart", Chat = server.Chat[3..],
                PreviousLevel = server.SavedLevel, Pid = 11, Listener = new ServerListener(11, "127.0.0.1", Port) });
    }

    private int Cut(Trace trace, string dir)
    {
        var source = MediaFrames.Generate(Plan.Seed("A"), "A", "R01-cut", number, "chunks.gif");
        File.WriteAllBytes(Path.Combine(dir, "interrupted.bin"), source);
        int barrier = Barrier("INTERRUPT");
        trace.Add("INTERRUPT_BEGIN", new { barrier });
        string transfer_id = trace.Wire(source, cut: number);
        string point = number == 1 ? Protocol.Encode(new { type = "UPLOAD_CUT", transfer_id, barrier }) :
            Protocol.Encode(new { type = "STORED_HELD", transfer_id, barrier, @ref = $"ci://{Guid.NewGuid():N}.gif",
                sha256 = Protocol.Hash(source), ttl_seconds = 60 });
        File.WriteAllText(Path.Combine(dir, "breakpoint.json"), point);
        int left = trace.Add("DISCONNECTED", new { transfer_id });
        Left();
        int resume = Barrier("RESUME", left, roster: number * 2);
        trace.Generation++;
        trace.Add("JOINED", new { player = NetworkPlan.Player("A"), world = World, barrier = resume });
        trace.Handshake();
        Online();
        return trace.Add("DRAINED", new { transfer_id, draft_unchanged = true });
    }

    private void Publish(Trace up, Trace down, Transfer step)
    {
        string dir = Directory.CreateDirectory(Path.Combine(Proof, step.DirectoryName)).FullName;
        int drained = Plan.Reconnect ? Cut(up, dir) : 0;
        var source = MediaFrames.Generate(Plan.Seed(step.Sender), step.Sender, step.Case, number, step.Asset);
        File.WriteAllBytes(Path.Combine(dir, "source.bin"), source);
        if (Plan.Raw)
        {
            down.Add("RAW_LEAVE", new { barrier = Barrier("RAW_LEAVE") });
            Log("There are 1 of a max of 20 players online: ChatImageA");
            int resume = Barrier("REJOIN", b: down.Add("OFFLINE", new {}), roster: 2);
            down.Add("RAW_ONLY", new { barrier = resume });
            JoinAgain(down, "B", resume, 16);
            Online();
        }
        up.Add("BEGIN", new { barrier = Barrier("SEND", drained, roster: Plan.Reconnect ? number * 2 + 1 :
            Plan.Raw ? 3 : Plan.Restart && number == 2 ? 2 : 0) });
        string id = up.Wire(source), reference = $"ci://{Guid.NewGuid():N}{step.Extension}", sha256 = Protocol.Hash(source);
        up.Add("STORED", new { transfer_id = id, @ref = reference, sha256, size = source.Length, ttl_seconds = 60 });
        string message = $"[[CICode,url={reference},name=Probe-{number}]]";
        int sent = up.Add("CHAT_SENT", new { message });
        Say(step.Sender, message);
        int received = down.Add("CHAT_RECEIVED", new { message, from = NetworkPlan.Player(step.Sender) });
        bool forward = step.Sender == "A";
        int move = forward ? Barrier("MOVE", sent, received) : Barrier("MOVE", received, sent);
        int moved = up.Add("SOURCE_MOVED", new { barrier = move, original_missing = true, sha256 });
        if (number == 7)
        {
            up.Add("LEFT", new { barrier = move });
            Left();
        }
        int open = Barrier("OPEN", forward ? moved : 0, forward ? 0 : moved, number == 7 ? 2 : 0);
        down.Add("PERMITTED", new { barrier = open });
        down.Add("HOVER", new { @ref = reference });
        long hit = down.Time;
        if (Plan.Restart && number == 1)
        {
            string transfer_id = down.Wire(source, reference, cut: 1);
            Barrier("RESTART", b: down.Add("DOWNLOAD_CUT", new { transfer_id, index = 1 }));
            down.Add("ACK", new { transfer_id, next = 1 });
            int resume = Barrier("REJOIN", up.Add("OFFLINE", new {}), down.Add("OFFLINE", new {}));
            JoinAgain(up, "A", resume);
            JoinAgain(down, "B", resume);
            down.Add("DISCARDED", new { @ref = reference, samples = 0, disk_delta = 0 });
            return;
        }
        File.WriteAllBytes(Path.Combine(dir, "cache.bin"), source);
        down.Wire(source, reference);
        Capture(dir, source, down, hit, reference);
        down.Add("CACHE", new { @ref = reference, sha256 });
        int done = down.Add("PREVIEW_DONE", new { @ref = reference });
        Barrier("DONE", forward ? 0 : done, forward ? done : 0);
    }

    private static void Capture(string dir, byte[] source, Trace trace, long hit, string reference)
    {
        string folder = Directory.CreateDirectory(Path.Combine(dir, "frames")).FullName;
        using var codec = SKCodec.Create(new MemoryStream(source));
        int count = codec.EncodedFormat == SKEncodedImageFormat.Png ? 1 : codec.FrameCount;
        int width = codec.Info.Width, height = codec.Info.Height;
        string prefix = count switch { 1 => "", 4 => "gif-", _ => "chunks-" };
        using var csv = new StreamWriter(Path.Combine(folder, "frames.csv"));
        int samples = count == 1 ? 1 : 2 * count + 6;
        for (int i = 0; i < samples + 2; i++)
        {
            bool away = i == samples, back = i == samples + 1;
            if (back)
            {
                trace.Add("HOVER", new { @ref = reference });
                hit = trace.Time;
            }
            trace.Time += 300_000_000;
            string name = prefix + (away ? "away" : back ? "return" : count == 1 ? "chart" : $"{i:D3}");
            csv.WriteLine($"{name},{trace.Time},{hit},260,140,1,5,5,{width},{height},260,140,{(away ? "0,0" : "10,20")}");
            using var decoded = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
            Assert.Equal(SKCodecResult.Success, codec.GetPixels(decoded.Info, decoded.GetPixels(), new SKCodecOptions(i % count)));
            bool crop = i > 0 && i < samples;
            using var screenshot = new SKBitmap(crop ? width : 260, crop ? height : 140);
            using var canvas = new SKCanvas(screenshot);
            canvas.Clear(new SKColor(16, 0, 16));
            screenshot.SetPixel(0, 0, SKColors.White);
            if (!away) canvas.DrawBitmap(decoded, crop ? 0 : 5, crop ? 0 : 5);
            using var data = screenshot.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(Path.Combine(folder, name + ".png"), data.ToArray());
        }
    }

    public void Verify(string? only = null)
    {
        if (only == null) NetworkCases.Verify(Root, Assignment, Assignment.Plan.Cases);
        else NetworkCases.VerifyCase(Root, Assignment, Assignment.Plan.Cases, only);
    }

    public void Dispose() => temp.Delete(recursive: true);
}
