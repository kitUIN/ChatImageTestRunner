using Runner.Core;
using Runner.Multiplayer;
using Runner.Testing;

namespace Runner.Tests;

internal sealed partial class MultiplayerFixture
{
    private static void JoinAgain(Trace trace, string role, int barrier, int features = 17)
    {
        trace.Generation++;
        trace.Add("JOINED", new { player = NetworkPlan.Player(role), world = World, barrier });
        trace.Handshake(features);
    }

    private void Duplex(Trace a, Trace b)
    {
        number = 1;
        a.Current = b.Current = Plan.Steps[0];
        int start = Barrier("DUAL");
        var peers = new Dictionary<string, Trace> { ["A"] = a, ["B"] = b };
        var steps = new List<(Transfer Transfer, byte[] Data, string Ref, int Sent, int Held)>();
        foreach (var transfer in Plan.Steps)
        {
            string role = transfer.Sender;
            var sender = peers[role];
            var bytes = MediaFrames.Generate(Plan.Seed(role), role, transfer.Case, transfer.Number, transfer.Asset);
            sender.Add("DUPLEX_BEGIN", new { barrier = start, file_name = "shared.gif" });
            int held = 0;
            var id = sender.Wire(bytes, onAccept: transfer_id =>
            {
                held = sender.Add("ACCEPT_HELD", new { transfer_id });
                sender.Add("UNLOCKED", new { transfer_id, barrier = start + 1 });
            });
            string reference = $"ci://{Guid.NewGuid():N}.gif";
            sender.Add("STORED", new { transfer_id = id, @ref = reference, sha256 = Protocol.Hash(bytes), size = bytes.Length, ttl_seconds = 60 });
            string message = $"[[CICode,url={reference},name=Probe-1]]";
            Say(role, message);
            steps.Add((transfer, bytes, reference, sender.Add("CHAT_SENT", new { message }), held));
        }
        Barrier("UNLOCK", steps[0].Held, steps[1].Held);
        var moved = new Dictionary<string, int>();
        foreach (var (transfer, bytes, reference, sent, _) in steps)
        {
            var receiver = peers[transfer.Receiver];
            int incoming = receiver.Add("CHAT_RECEIVED", new { message = $"[[CICode,url={reference},name=Probe-1]]",
                from = NetworkPlan.Player(transfer.Sender) });
            int barrier = transfer.Sender == "A" ? Barrier("MOVE", sent, incoming) : Barrier("MOVE", incoming, sent);
            moved[transfer.Sender] = peers[transfer.Sender].Add("SOURCE_MOVED",
                new { barrier, original_missing = true, sha256 = Protocol.Hash(bytes) });
        }
        foreach (var (transfer, bytes, reference, _, _) in steps)
        {
            string dir = Directory.CreateDirectory(Path.Combine(Proof, transfer.DirectoryName)).FullName;
            File.WriteAllBytes(Path.Combine(dir, "source.bin"), bytes);
            File.WriteAllBytes(Path.Combine(dir, "cache.bin"), bytes);
            var receiver = peers[transfer.Receiver];
            bool forward = transfer.Sender == "A";
            int barrier = forward ? Barrier("OPEN", moved["A"]) : Barrier("OPEN", b: moved["B"]);
            receiver.Add("PERMITTED", new { barrier });
            receiver.Add("HOVER", new { @ref = reference });
            var hit = receiver.Time;
            receiver.Wire(bytes, reference);
            Capture(dir, bytes, receiver, hit, reference);
            receiver.Add("CACHE", new { @ref = reference, sha256 = Protocol.Hash(bytes) });
            int done = receiver.Add("PREVIEW_DONE", new { @ref = reference });
            Barrier("DONE", forward ? 0 : done, forward ? done : 0);
        }
    }
}

public sealed partial class MultiplayerTests
{
    [Fact]
    public void DuplexRequiresBothAcceptsHeldAndIndependentReferencesAndFrames()
    {
        using var setup = new MultiplayerFixture("R02");
        setup.Verify();
        setup.Verify("R02");
        ChangeEvent(setup, "B", 1, "ACCEPT_HELD", row => row["transfer_id"] = Guid.NewGuid().ToString("N"));
        ChangeEvent(setup, "A", 1, "UNLOCKED", row => row["barrier"] = 1);
        ChangeEvent(setup, "A", 1, "DUPLEX_BEGIN", row => row["file_name"] = "different.gif");
        ChangeJson(setup, "session.json", node => node["controls"]![2]!["b"] = 0);
        File.Copy(Path.Combine(setup.Proof, "step-1", "cache.bin"), Path.Combine(setup.Proof, "step-2", "cache.bin"), true);
        Assert.Throws<InvalidDataException>(() => setup.Verify());
    }

    [Fact]
    public void RawRequiresBOnlyReconnectAndNoCompressionInBothHelloAndDownload()
    {
        using var setup = new MultiplayerFixture("R03");
        setup.Verify();
        ChangeEvent(setup, "B", 1, "HELLO", row => row["features"] = 17);
        ChangeEvent(setup, "B", 1, "JOINED", row => row["generation"] = 1);
        ChangeEvent(setup, "B", 1, "DATA", row => { row["codec"] = 1; row["wire_len"] = 1; });
        ChangeJson(setup, "../server-network.json", item => item["events"]![8]!["text"] = "There are 1 of a max of 20 players online: ChatImageB");
    }

    [Fact]
    public void RestartRequiresInterruptedDownloadSameWorldNewConnectionsAndCleanCache()
    {
        using var setup = new MultiplayerFixture("R05");
        setup.Verify();
        ChangeEvent(setup, "B", 1, "DOWNLOAD_CUT", row => row["index"] = 0);
        ChangeEvent(setup, "B", 1, "DISCARDED", row => row["samples"] = 1);
        ChangeEvent(setup, "B", 1, "DISCARDED", row => row["disk_delta"] = 1);
        ChangeEvent(setup, "A", 1, "JOINED", row => row["generation"] = 1);
        ChangeJson(setup, "../server-network-restart.json", item => item["previousLevel"] = new string('b', 64));
        File.Delete(Path.Combine(setup.Proof, "..", "server-network-restart.json"));
        Assert.Throws<InvalidDataException>(() => setup.Verify());
    }
}
