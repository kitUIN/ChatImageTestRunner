using Runner.Core;
using Runner.Minecraft;

namespace Runner.Multiplayer;

internal sealed record Transfer(int Number, string Case, string Sender, string Asset)
{
    public string Receiver => Sender == "A" ? "B" : "A";
    public string Extension => Path.GetExtension(Asset);
    public string DirectoryName => $"step-{Number}";
}

internal sealed class NetworkPlan
{
    static readonly string[] Network = ["N01", "N02", "N03", "N04", "N05", "N06"];
    static readonly string[] Assets = ["chart.png", "loop.gif", "chunks.gif"];

    public Assignment Task { get; }
    public string Through { get; }
    public Transfer[] Steps { get; }
    public bool Reconnect => Through == "R01";
    public bool Duplex => Through == "R02";
    public bool Raw => Through == "R03";
    public bool Restart => Through == "R05";
    public int LastStep => Duplex ? 1 : Steps.Length;
    public string Node { get; }
    public string Lease { get; }
    public string Release => $"CHATIMAGE_RELEASE {Task.RunId} {Task.Plan.Release.Sha256} 1.20.1 47.4.32 17";

    public NetworkPlan(Assignment task, string[] cases)
    {
        task.Validate(task.Node, ForgeRuntime.LockSha256);
        if (cases is not { Length: > 0 } || task.Plan.ServerLock != ServerRuntime.LockSha256 ||
            !task.Plan.IsNetwork || !cases.SequenceEqual(task.Plan.Cases) ||
            cases is not (["R01"] or ["R02"] or ["R03"] or ["R05"]) && !cases.SequenceEqual(Network.Take(cases.Length)))
            throw new InvalidDataException("联机组必须从 N01 连续执行，恢复用例需要独立会话");
        Task = task;
        Through = cases[^1];
        // Bind both driver traces to the exact assignment, without exporting a node name or a credential.
        Node = Protocol.Digest(task.Node)[..32];
        Lease = Protocol.Digest(new { task, Through })[..32];
        Steps = Enumerable.Range(1, Count(Through)).Select(i =>
            Reconnect || Duplex || Raw || Restart ? new Transfer(i, Through, Duplex && i == 2 ? "B" : "A", "chunks.gif") :
            i == 7 ? new Transfer(i, "N06", "A", "chunks.gif") :
            new Transfer(i, i <= 3 ? "N02" : "N05", i <= 3 ? "A" : "B", Assets[(i - 1) % 3])).ToArray();
    }

    public static int Count(string through) => through switch
    {
        "N01" => 0, "N02" or "N03" or "N04" => 3,
        "N05" => 6, "N06" => 7, "R01" or "R02" or "R05" => 2, "R03" => 1,
        _ => throw new InvalidDataException("未知联机用例")
    };

    public string Seed(string role) => Protocol.Digest(new { Task, role, media = 1 })[..32];

    // Minecraft's offline UUIDs for OfflinePlayer:ChatImageA and OfflinePlayer:ChatImageB.
    public static string Player(string role) => role switch
    {
        "A" => "c50fae525a983d32b436f6c1fc3f8f72",
        "B" => "1ad2be5de02a30b8a8ed25541eaa9f8b",
        _ => throw new InvalidDataException("未知联机玩家")
    };
}

// A and B refer to each driver's local sequence numbers. Roster is an ordinal of
// successful server list observations, zero when the action needs no server barrier.
internal sealed record Barrier(int Seq, int Step, string Action, int A = 0, int B = 0, int Roster = 0);
internal sealed record ClientExit(string Role, string Release, int LoginReads, int Commands, int Stop, int Code, int Events);
internal sealed record Session(string Lease, string Through, string World, int Port, Barrier[] Controls, ClientExit[] Exits);
