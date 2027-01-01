using System.Text;
using System.Text.Json.Nodes;
using Runner.Core;
using Runner.Multiplayer;

namespace Runner.Tests;

public sealed partial class MultiplayerTests
{
    [Fact]
    public async Task LocalConsentAndCancellationAreCheckedBeforeAnyInstanceIsCreated()
    {
        using var setup = new MultiplayerFixture("N01");
        string unused = Path.Combine(setup.Root, "must-not-be-created");
        Task Run(CancellationToken ct) => NetworkCases.RunAsync("", "", "", setup.Assignment, unused,
            ["N01"], false, _ => throw new InvalidOperationException("Should not launch"), ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Run(default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(new CancellationToken(true)));
        Assert.False(Directory.Exists(unused));
    }

    [Fact]
    public async Task EarlyZeroExitCancelsTheRosterAndPartialEvidenceIsNeverAccepted()
    {
        using var setup = new MultiplayerFixture("N01");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clients = new Dictionary<string, Client>
        {
            ["A"] = new("A", setup.Root, exited.Task),
            ["B"] = new("B", setup.Root, new TaskCompletionSource<int>().Task)
        };
        var coordinator = new Coordinator(setup.Plan, setup.Proof, clients, () => { }, (_, ct) =>
        {
            exited.SetResult(0);
            return Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }, timeout.Token);
        await Assert.ThrowsAsync<InvalidDataException>(coordinator.LoginAsync);
        coordinator.SavePartial();
        Assert.True(File.Exists(Path.Combine(setup.Proof, "partial.json")));
        Assert.Throws<InvalidDataException>(() => setup.Verify());
    }

    [Fact]
    public async Task CoordinatorUsesOnlyActionSignalsAndReplaysAnExtractedBundle()
    {
        using var setup = new MultiplayerFixture("N01");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var root = Path.Combine(setup.Root, "worker", setup.Assignment.RunId);
        var proof = Directory.CreateDirectory(Path.Combine(root, "proof", "network")).FullName;
        var clients = new Dictionary<string, Client>();
        string server = "server-network.json";
        File.Copy(Path.Combine(setup.Root, "proof", server), Path.Combine(root, "proof", server));
        var transcript = Protocol.Decode<Session>(File.ReadAllText(Path.Combine(setup.Proof, "session.json")));

        async Task<int> FakeDriver(string role, string folder)
        {
            string[] events = File.ReadAllLines(Path.Combine(setup.Proof, role + ".jsonl"));
            string trace = Path.Combine(folder, "events.jsonl");
            File.WriteAllLines(trace, events[..4]);
            File.WriteAllLines(Path.Combine(folder, $"network-{role}.log"), [setup.Plan.Release, "private log"]);
            foreach (int i in new[] { 1, 2 })
            {
                string command = Path.Combine(folder, "commands", $"{i}.txt");
                while (!File.Exists(command)) await Task.Delay(10, token);
                Assert.Equal(i == 1 ? "TEXT 0 0\n" : "STOP 1 2\n", File.ReadAllText(command));
                if (i == 1) File.AppendAllLines(trace, events[4..]);
                string ack = Path.Combine(folder, "acks", $"{i}.txt");
                File.WriteAllText(ack + ".tmp", "ok\n");
                File.Move(ack + ".tmp", ack);
            }
            return 0;
        }

        int rosters = 0;
        var coordinator = new Coordinator(setup.Plan, proof, clients, () => { }, (names, _) =>
        {
            Assert.Equal(new[] { "ChatImageA", "ChatImageB" }, names);
            rosters++;
            return Task.CompletedTask;
        }, token);
        foreach (string role in new[] { "A", "B" })
        {
            var folder = Path.Combine(root, role);
            Directory.CreateDirectory(Path.Combine(folder, "commands"));
            Directory.CreateDirectory(Path.Combine(folder, "acks"));
            clients.Add(role, new Client(role, folder, FakeDriver(role, folder)));
            await coordinator.JoinAsync(clients[role]);
        }
        await coordinator.LoginAsync();
        await coordinator.StopAsync(transcript.World, transcript.Port);
        Assert.Equal(1, rosters);
        var bundle = ProofBundle.Pack(root, setup.Assignment, 0, token);
        var result = BootResult.Create(setup.Assignment, 0, "", []) with { Bundle = bundle };
        string report = Path.Combine(setup.Root, "controller", setup.Assignment.RunId);
        ProofBundle.Extract(ProofBundle.Package(root), report, result);
        Assert.All(Directory.GetFiles(report, "*", SearchOption.AllDirectories),
            path => Assert.DoesNotContain("private log", File.ReadAllText(path)));
        NetworkCases.Verify(report, setup.Assignment, ["N01"]);
    }

    [Fact]
    public void ReplaysBidirectionalChatFromProofAloneAndBindsTheAssignment()
    {
        using var setup = new MultiplayerFixture("N01");
        setup.Verify();
        var job = setup.Assignment;
        foreach (var other in new[] { job with { Attempt = 2 }, job with { Node = "another" }, job with { RunId = Protocol.RunId() } })
            Assert.Throws<InvalidDataException>(() => NetworkCases.Verify(setup.Root, other, ["N01"]));
        foreach (var cases in new string[][] { [], ["N02"], ["R01"], ["N01", "R01"], ["N01", "N02"] })
            Assert.Throws<InvalidDataException>(() => NetworkCases.Verify(setup.Root, job, cases));
        Assert.Throws<InvalidDataException>(() => setup.Verify("N02"));
        File.Delete(Path.Combine(setup.Proof, "B.jsonl"));
        Assert.Throws<InvalidDataException>(() => setup.Verify());
    }

    [Fact]
    public void RejectsMissingRosterWrongPlayerReleaseMismatchAndEarlyExits()
    {
        using var setup = new MultiplayerFixture("N01");
        ChangeJson(setup, "../server-network.json", item => item["chat"]![0]!["sha256"] = new string('0', 64));
        ChangeJson(setup, "../server-network.json", item => item["events"]![7]!["text"] = "There are 1 of a max of 20 players online: ChatImageA");
        ChangeJson(setup, "session.json", item => item["exits"]![0]!["code"] = 1);
        ChangeJson(setup, "session.json", item => item["exits"]![1]!["release"] = "old");
        ChangeJson(setup, "session.json", item => item["controls"]![2]!["a"] = 0);
        ChangeEvent(setup, "A", 0, "TEXT_RECEIVED", row => row["from"] = NetworkPlan.Player("A"));
        ChangeEvent(setup, "B", 0, "WELCOME", row => row["features"] = 31);
        ChangeEvent(setup, "A", 0, "JOINED", row => row["monotonic_ns"] = 0);
        ChangeEvent(setup, "B", 0, "HELLO", row => row["seq"] = 2);
        ChangeEvent(setup, "A", 0, "LOADED", row => row["lease_id"] = Guid.NewGuid().ToString("N"));
    }

    [Fact]
    public void SevenTransmissionsRequireFreshSourceCacheBothDirectionsAndRealFrameContent()
    {
        using var setup = new MultiplayerFixture("N06");
        foreach (var id in setup.Assignment.Plan.Cases) setup.Verify(id);
        ChangeEvent(setup, "A", 1, "SOURCE_MOVED", row => row["original_missing"] = false);
        ChangeEvent(setup, "B", 1, "PERMITTED", row => row["barrier"] = 0);
        ChangeEvent(setup, "A", 3, "DATA", row => row["sha256"] = new string('a', 64));
        ChangeEvent(setup, "B", 3, "ACK", row => row["next"] = 1);
        ChangeEvent(setup, "A", 4, "GET", row => row["ref"] = $"ci://{Guid.NewGuid():N}.png");
        ChangeEvent(setup, "B", 5, "DATA", row => row["codec"] = 2);
        ChangeEvent(setup, "A", 6, "META", row => row["chunk_size"] = 24577);
        ChangeEvent(setup, "A", 7, "LEFT", row => row["barrier"] = 0);
        ChangeEvent(setup, "B", 7, "HOVER", row => row["monotonic_ns"] = row["monotonic_ns"]!.GetValue<long>() + 1);
        ChangeJson(setup, "session.json", item => item["controls"]![27]!["roster"] = 0);
        ChangeJson(setup, "../server-network.json", item => item["events"]![8]!["text"] = "There are 1 of a max of 20 players online: ChatImageA");

        File.WriteAllBytes(Path.Combine(setup.Proof, "step-7", "frames", "chunks-008.png"), [1, 2, 3]);
        Assert.Throws<InvalidDataException>(() => setup.Verify());
        setup.Verify("N05");
        File.Delete(Path.Combine(setup.Proof, "step-4", "cache.bin"));
        Assert.Throws<InvalidDataException>(() => setup.Verify("N05"));
        setup.Verify("N04");
        File.Delete(Path.Combine(setup.Proof, "step-1", "frames", "chart.png"));
        Assert.Throws<InvalidDataException>(() => setup.Verify("N04"));
        setup.Verify("N03");
        File.Delete(Path.Combine(setup.Proof, "step-2", "cache.bin"));
        Assert.Throws<InvalidDataException>(() => setup.Verify("N03"));
        setup.Verify("N02");
        File.Delete(Path.Combine(setup.Proof, "step-3", "source.bin"));
        Assert.Throws<InvalidDataException>(() => setup.Verify("N02"));
    }

    [Theory]
    [InlineData("N02", 3)]
    [InlineData("N03", 3)]
    [InlineData("N04", 3)]
    [InlineData("N05", 6)]
    public void ShorterSessionsStillRequireTheLastTransmissionAndItsFrames(string through, int count)
    {
        using var setup = new MultiplayerFixture(through);
        Assert.Equal(count, setup.Plan.Steps.Length);
        setup.Verify();
        File.Delete(Path.Combine(setup.Proof, $"step-{count}", "frames", "chunks-return.png"));
        Assert.Throws<InvalidDataException>(() => setup.Verify());
    }

    [Fact]
    public void SamplingGapIsAttributedToItsPlaybackStepWithoutLosingWholeSessionChecks()
    {
        using var setup = new MultiplayerFixture("N06");
        foreach (var (step, owner) in new[] { (2, "N04"), (5, "N05"), (7, "N06") })
        {
            string path = Path.Combine(setup.Proof, $"step-{step}", "frames", "frames.csv");
            var rows = File.ReadAllLines(path);
            string[] changed = rows.ToArray();
            var columns = rows[4].Split(',');
            columns[1] = (long.Parse(columns[1]) + 100_000_000).ToString();
            changed[4] = string.Join(',', columns);
            File.WriteAllLines(path, changed);
            var failure = Assert.Throws<InvalidDataException>(() => setup.Verify());
            Assert.Contains("400 ms", failure.Message);
            foreach (var id in setup.Assignment.Plan.Cases)
            {
                if (id == owner) Assert.Throws<InvalidDataException>(() => setup.Verify(id));
                else setup.Verify(id);
            }
            File.WriteAllLines(path, rows);
        }
        File.Delete(Path.Combine(setup.Proof, "step-2", "frames", "gif-004.png"));
        Assert.Throws<InvalidDataException>(() => setup.Verify("N05"));
        Assert.Throws<InvalidDataException>(() => setup.Verify("N06"));
    }

    [Fact]
    public void TwoReconnectsRequireActualCutsNewGenerationsAndUnchangedDrafts()
    {
        using var setup = new MultiplayerFixture("R01");
        setup.Verify();
        ChangeEvent(setup, "A", 1, "DISCONNECTED", row => row["transfer_id"] = Guid.NewGuid().ToString("N"));
        ChangeEvent(setup, "A", 1, "JOINED", row => row["generation"] = 1);
        ChangeEvent(setup, "A", 1, "DRAINED", row => row["draft_unchanged"] = false);
        ChangeEvent(setup, "A", 2, "FIN", row => row["type"] = "RECEIVED");
        ChangeEvent(setup, "A", 2, "DRAINED", row => row["barrier"] = 10);
        ChangeJson(setup, "step-1/breakpoint.json", item => item["barrier"] = 0);
        ChangeJson(setup, "step-2/breakpoint.json", item => item["sha256"] = new string('f', 64));
        ChangeJson(setup, "step-2/breakpoint.json", item => item["ttl_seconds"] = 0);
        ChangeJson(setup, "session.json", item => item["controls"]![8]!["roster"] = 2);
        ChangeJson(setup, "../server-network.json", item => item["chat"]!.AsArray().RemoveAt(3));
        File.Delete(Path.Combine(setup.Proof, "step-2", "interrupted.bin"));
        Assert.Throws<InvalidDataException>(() => setup.Verify());
    }

    [Fact]
    public void OnlyLiveReadsTolerateAnUnfinishedTailAndNoPrivateMessagesAreExported()
    {
        using var setup = new MultiplayerFixture("N01");
        ChangeEvent(setup, "B", 0, "TEXT_SENT", row => row["message"] = "private chat");
        ChangeEvent(setup, "A", 0, "TEXT_RECEIVED", row => row["path"] = @"C:\Users\Private");
        string path = Path.Combine(setup.Proof, "A.jsonl");
        File.AppendAllText(path, "{\"type\":", Encoding.UTF8);
        Assert.Equal(6, WireEvent.Read(path, live: true).Length);
        Assert.Throws<InvalidDataException>(() => setup.Verify());
    }

    private static void ChangeJson(MultiplayerFixture setup, string file, Action<JsonNode> change)
    {
        var path = Path.Combine(setup.Proof, file);
        string original = File.ReadAllText(path);
        var item = JsonNode.Parse(original)!;
        change(item);
        File.WriteAllText(path, item.ToJsonString());
        try { Assert.Throws<InvalidDataException>(() => setup.Verify()); }
        finally { File.WriteAllText(path, original); }
    }

    private static void ChangeEvent(MultiplayerFixture setup, string role, int step, string kind, Action<JsonNode> change)
    {
        var path = Path.Combine(setup.Proof, role + ".jsonl");
        string original = File.ReadAllText(path);
        var rows = File.ReadLines(path).Select(s => JsonNode.Parse(s)!).ToArray();
        change(rows.First(row => row["step"]!.GetValue<int>() == step && row["type"]!.GetValue<string>() == kind));
        File.WriteAllLines(path, rows.Select(r => r.ToJsonString()));
        try { Assert.Throws<InvalidDataException>(() => setup.Verify()); }
        finally { File.WriteAllText(path, original); }
    }
}
