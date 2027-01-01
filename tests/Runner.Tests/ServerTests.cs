using System.Text;
using Runner.Core;
using Runner.Minecraft;

namespace Runner.Tests;

public sealed class ServerTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("RunnerServerTests-");
    private const string Run = "20261229-174256-5862ffa5";
    private const string World = "ci-world-123abc456def";
    private const string Both = "There are 2 of a max of 20 players online: ChatImageB, ChatImageA";
    private const string Alone = "There are 1 of a max of 20 players online: ChatImageB";
    private static readonly string Sha = Protocol.Hash("release"u8);
    private static readonly string Saved = Protocol.Hash("level.dat"u8);
    private static readonly string[] ServerCases = ["S01", "S02"];
    private string DirectoryPath => Path.Combine(root.FullName, Run);

    [Fact]
    public void LockIsDistinctFromClientAndCoversBootstrapAndPatchedRuntime()
    {
        Assert.Empty(ServerRuntime.Files.Select(f => f.Path).Intersect(ForgeRuntime.Files.Select(f => f.Path)));
        Assert.Contains(ServerRuntime.Files, f => f.Path == "server/" + ServerRuntime.Bootstrap);
        Assert.Contains(ServerRuntime.Files, f => f.Path.EndsWith("-srg.jar", StringComparison.Ordinal));
        Assert.Contains(ServerRuntime.Files, f => f.Path.EndsWith("-server.jar", StringComparison.Ordinal));
        Assert.All(ServerRuntime.Files, file =>
        {
            Assert.StartsWith("server/libraries/", file.Path);
            Assert.DoesNotContain("..", file.Path);
            new Artifact(file.Sha256, file.Size).Validate();
        });
    }

    [Fact]
    public async Task MissingLocalConsentBlocksBothEntryPointsBeforeAnyWrites()
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ServerRuntime.RunAsync("", "", Sha, DirectoryPath, ServerCases, false, _ => { }, CancellationToken.None));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ServerRuntime.StartAsync("", "", Sha, DirectoryPath, false, CancellationToken.None));
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    [Fact]
    public void ExistingRefusalCannotBeOverwrittenOrDeletedBySessionCleanup()
    {
        var server = new ServerInstance(root.FullName, DirectoryPath, "", World, 25565, Sha);
        var path = Path.Combine(root.FullName, "eula.txt");
        File.WriteAllText(path, "eula=false");
        Assert.Throws<IOException>(server.PrepareConsent);
        server.RemoveConsent();
        Assert.Equal("eula=false", File.ReadAllText(path));
    }

    [Fact]
    public void IsolatedFlatServerStaysPeacefulAcrossRestart()
    {
        if (!OperatingSystem.IsWindows() || System.Runtime.InteropServices.RuntimeInformation.OSArchitecture !=
            System.Runtime.InteropServices.Architecture.X64) return;
        Directory.CreateDirectory(DirectoryPath);
        var release = Path.Combine(root.FullName, "release.jar");
        File.WriteAllBytes(release, "release"u8.ToArray());
        var instance = ServerInstance.CreateLocal(root.FullName, release, Sha, DirectoryPath, true, default);
        string path = Path.Combine(instance.Root, "server.properties");
        var initial = File.ReadAllText(path);
        Assert.Contains("difficulty=peaceful", initial);
        Assert.Contains("level-type=minecraft\\:flat", initial);
        instance.CheckSettings();
        File.WriteAllText(path, initial.Replace("difficulty=peaceful", "difficulty=normal"));
        Assert.Throws<InvalidDataException>(instance.CheckSettings);
    }

    [Fact]
    public async Task SettingsRetryTransientWindowsLocksButRejectPersistentLocksAndChangedSettings()
    {
        if (!OperatingSystem.IsWindows() || System.Runtime.InteropServices.RuntimeInformation.OSArchitecture !=
            System.Runtime.InteropServices.Architecture.X64) return;
        Directory.CreateDirectory(DirectoryPath);
        string release = Path.Combine(root.FullName, "release.jar");
        File.WriteAllBytes(release, "release"u8.ToArray());
        var instance = ServerInstance.CreateLocal(root.FullName, release, Sha, DirectoryPath, true, default);
        string path = Path.Combine(instance.Root, "server.properties");
        using (var held = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var check = Task.Run(instance.CheckSettings);
            await Task.Delay(120);
            held.Dispose();
            await check;
        }
        using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Throws<IOException>(instance.CheckSettings);
        File.AppendAllText(path, "server-ip=0.0.0.0\n");
        Assert.Throws<InvalidDataException>(instance.CheckSettings);
    }

    [Fact]
    public void TcpOwnerRowsUseNetworkOrderForThePortAndLittleEndianForThePid()
    {
        byte[] table = [1,0,0,0, 2,0,0,0, 127,0,0,1, 0x63,0xdd,0,0, 0,0,0,0, 0,0,0,0, 0x34,0x12,0,0];
        Assert.Equal(new ServerListener(0x1234, "127.0.0.1", 25565), Assert.Single(ServerEndpoint.ParseListeners(table)));
        Assert.Throws<InvalidDataException>(() => ServerEndpoint.ParseListeners(table.AsSpan(0, 27)));
    }

    [Fact]
    public async Task StatusHandshakeRequiresExactPacketAndProtocol()
    {
        static MemoryStream Packet(int protocol, int surplus = 0)
        {
            var bytes = Encoding.UTF8.GetBytes($"{{\"version\":{{\"name\":\"1.20.1\",\"protocol\":{protocol}}}}}");
            return new MemoryStream([(byte)(bytes.Length + 2 + surplus), 0, (byte)bytes.Length, .. bytes, .. new byte[surplus]]);
        }
        Assert.Equal(new ServerVersion("1.20.1", 763), await ServerEndpoint.ReadVersionAsync(Packet(763), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => ServerEndpoint.ReadVersionAsync(Packet(762), default));
        await Assert.ThrowsAsync<InvalidDataException>(() => ServerEndpoint.ReadVersionAsync(Packet(763, 1), default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ServerEndpoint.ReadVersionAsync(new MemoryStream([0xff, 0xff, 0xff, 0xff]), default));
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            ServerEndpoint.ReadVersionAsync(new MemoryStream([10, 0, 8, 1]), default));
    }

    [Fact]
    public void ClassLoadEvidenceBindsBothClassesToTheActualJarAndHidesLocalPaths()
    {
        var path = Path.Combine(root.FullName, "classes.log");
        var jar = Path.Combine(root.FullName, "instance with space", "mods", ServerRuntime.ReleaseName);
        var source = "union:/" + new Uri(jar).AbsolutePath.TrimStart('/') + "%23102!/";
        string[] lines =
        [
            $"[1.234s][info][class,load] io.github.kituin.chatimage.ChatImage source: {source}",
            $"[2.234s][info][class,load] io.github.kituin.chatimage.network.ChatImagePacket source: {source}"
        ];
        File.WriteAllLines(path, lines);
        var classes = ServerRuntime.ReadClasses(path, jar);
        Assert.Equal(2, classes.Length);
        Assert.All(classes, name => Assert.DoesNotContain(root.Name, name));
        Assert.Throws<InvalidDataException>(() => ServerRuntime.ReadClasses(path, jar + ".different"));
        File.WriteAllLines(path, lines.Take(1));
        Assert.Throws<InvalidDataException>(() => ServerRuntime.ReadClasses(path, jar));
    }

    [Fact]
    public void FirstBootStandsAloneAndRestartMustReadFromTheSavedWorld()
    {
        ServerRuntime.SaveProof(DirectoryPath, Proof("S01"));
        ServerRuntime.VerifyCase(DirectoryPath, Sha, ServerCases, "S01");
        Assert.Throws<InvalidDataException>(() => ServerRuntime.Verify(DirectoryPath, Sha, ServerCases));
        ServerRuntime.SaveProof(DirectoryPath, Proof("S02"));
        ServerRuntime.Verify(DirectoryPath, Sha, ServerCases);
        Assert.Throws<InvalidDataException>(() => ServerRuntime.Verify(DirectoryPath, Saved, ServerCases));
    }

    [Fact]
    public void RejectsChangedIdentityPortOwnerReleaseWorldAndRestartMarker()
    {
        var first = Proof("S01");
        ServerRuntime.SaveProof(DirectoryPath, first);
        var second = Proof("S02");
        ServerProof[] tampered =
        [
            second with { Pid = first.Pid },
            second with { Listener = second.Listener with { Address = "0.0.0.0" } },
            second with { Version = second.Version with { Protocol = 762 } },
            second with { RunId = "20261229-174256-acbd1234" },
            second with { PreviousLevel = Protocol.Hash("different level"u8) },
            second with { Marker = 42, Events = Events(["Probe has 42 [ci_world]"]) },
            second with { World = "ci-world-aaaaaaaaaaaa" },
            second with { Runtime = Saved },
            second with { Classes = [] },
            second with { Released = false },
            second with { ExitCode = 1 },
            second with { Events = first.Events },
            second with { Events = second.Events[..^1] }
        ];
        foreach (var proof in tampered)
        {
            ServerRuntime.SaveProof(DirectoryPath, proof);
            Assert.Throws<InvalidDataException>(() => ServerRuntime.Verify(DirectoryPath, Sha, ServerCases));
            File.Delete(Path.Combine(DirectoryPath, "proof/server-S02.json"));
        }
    }

    [Fact]
    public void NetworkRequiresActualPlayerListsAtBothReconnectsAndRedactsMessages()
    {
        const string body = "private fixture";
        string? text = LiveServer.ParseLine($"[12:34:56] [Server thread/INFO] [minecraft/MinecraftServer]: [Not Secure] <ChatImageA> {body}");
        Assert.NotNull(text);
        var message = ServerRuntime.ReadChat(16, text);
        Assert.Equal(new ServerMessage(16, "A", Protocol.Hash(Encoding.UTF8.GetBytes(body))), message);
        var proof = Proof("network") with { Events = Events([Both, Alone, Both]), Chat = [message!] };
        ServerRuntime.SaveProof(DirectoryPath, proof);
        var path = Path.Combine(DirectoryPath, "proof/server-network.json");
        Assert.DoesNotContain(body, File.ReadAllText(path));
        ServerRuntime.Verify(DirectoryPath, Sha, ["N01"]);
        ServerRuntime.Verify(DirectoryPath, Sha, ["N01", "N06"]);
        Assert.Throws<InvalidDataException>(() => ServerRuntime.Verify(DirectoryPath, Sha, ["R01"]));
        File.Delete(path);
        ServerRuntime.SaveProof(DirectoryPath, proof with { Events = Events([Both, Alone, Both, Alone, Both]) });
        ServerRuntime.Verify(DirectoryPath, Sha, ["R01"]);
        Assert.Throws<InvalidDataException>(() => ServerRuntime.Players(Both.Replace("ChatImageB", "ChatImageA")));
        Assert.Throws<InvalidDataException>(() => ServerRuntime.Players(Alone.Replace("1 of", "2 of")));
    }

    private static ServerProof Proof(string phase)
    {
        bool restart = phase == "S02";
        int pid = restart ? 20 : 10;
        string[] middle = phase switch
        {
            "S01" => ["Created new objective [ci_world]", "Set [ci_world] for Probe to 123", "Probe has 123 [ci_world]"],
            "S02" => ["Probe has 123 [ci_world]"],
            _ => [Both]
        };
        return new ServerProof(Run, phase, World, 25565, Sha, ServerRuntime.LockSha256, pid,
            new ServerListener(pid, "127.0.0.1", 25565), new ServerVersion("1.20.1", 763),
            ["io.github.kituin.chatimage.ChatImage source: mods/ChatImage-release.jar",
                "io.github.kituin.chatimage.network.ChatImagePacket source: mods/ChatImage-release.jar"],
            phase == "network" ? null : 123, restart ? Saved : null, Saved, Events(middle), [], 0, true);
    }

    private static ServerObservation[] Events(string[] middle)
    {
        string[] lines =
        [
            ServerRuntime.Java, ServerRuntime.Forge, "Starting Minecraft server on 127.0.0.1:25565", ServerRuntime.Offline,
            $"Preparing level \"{World}\"", "Done (4.123s)! For help, type \"help\"", ServerRuntime.Empty,
            .. middle, "Stopping server", "Saving worlds", ServerRuntime.Saved
        ];
        return lines.Select((text, index) => new ServerObservation(index * 2 + 1, text)).ToArray();
    }

    public void Dispose() => root.Delete(recursive: true);
}
