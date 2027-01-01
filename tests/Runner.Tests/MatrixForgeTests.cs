using System.Text.Json;
using Runner.Core;
using Runner.Minecraft;
using Runner.Services;
using Runner.Services.Compatibility;

namespace Runner.Tests;

public sealed class MatrixForgeTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("runner-forge-matrix-");
    private const string Challenge = "0123456789abcdef0123456789abcdef";
    private static readonly Artifact Driver = new(Protocol.Digest("driver"), 170);
    private static readonly Artifact Mod = new(Protocol.Digest("release"), 190);
    private static readonly MatrixItem Single = new("V41.single.V41", "V41", "native", "1.20.1", "Forge",
        "47.4.32", "single", "V41", null, [Mod.Sha256], "L2", "client", "Forge", "Forge", "47.4.32",
        "仅 ChatImage", "Oculus + Embeddium", ["boot", "world", "chat", "media", "gif"], [],
        ["ChatImage-2.0.0+1.20.1+forge.jar"], "");
    private static readonly MatrixItem Network = Single with
    {
        Id = "V41.network.V41", Case = "network", Layer = "L4", Deployment = "mod",
        Checks = ["N01", "N02", "N03", "N04", "N05"]
    };

    public void Dispose() => root.Delete(true);

    private static MatrixForge.Receipt Sample(MatrixItem item)
    {
        bool network = item.Case == "network";
        var profile = new MatrixForge.Profile(Protocol.Digest("input"), Mod, Protocol.Digest("core"),
            ForgeRuntime.LockSha256, network ? ServerRuntime.LockSha256 : null, true);
        string[] names = network ? ["S01,S02", "N01,N02,N03,N04,N05"] : ["boot,world,chat", "media,gif"];
        MatrixForge.Session Session(string name)
        {
            var task = MatrixForge.Assign(item, Challenge, profile, Driver, name, Protocol.RunId());
            return Wrap(BootResult.Create(task, 0, "", []) with { Bundle = new(Protocol.Digest(name), 12000) });
        }
        return new("PASS", Protocol.Digest(item), Challenge, profile, names.Select(Session).ToArray());
    }

    private static MatrixForge.Session Wrap(BootResult result) => new(result, Protocol.Digest(result));
    private static byte[] Encode(MatrixForge.Receipt receipt) => JsonSerializer.SerializeToUtf8Bytes(receipt, Protocol.Json);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequiresEveryOrderedSessionWithMatchingDriverRuntimeAndChallenge(bool network)
    {
        var item = network ? Network : Single;
        var receipt = Sample(item);
        var first = receipt.Sessions[0];
        var last = receipt.Sessions[1];
        var fingerprint = Protocol.Digest(receipt.Profile);
        void Verify(MatrixForge.Receipt value) => MatrixForge.Verify(item, Challenge, Encode(value), "PASS", fingerprint);
        void Reject(MatrixForge.Receipt value) => Assert.Throws<InvalidDataException>(() => Verify(value));
        Verify(receipt);
        Reject(receipt with { Sessions = [last] });
        Reject(receipt with { Sessions = [last, first] });
        Reject(receipt with { Challenge = Guid.NewGuid().ToString("N") });
        Reject(receipt with { ItemHash = Protocol.Digest("other") });
        Reject(receipt with { Profile = receipt.Profile with { Core = Protocol.Digest("other") } });
        Reject(receipt with { Sessions = [first, last with { Digest = first.Digest }] });
        Reject(receipt with { Sessions = [first, Wrap(last.Result with { Bundle = first.Result.Bundle })] });
        Reject(receipt with { Sessions = [first, Wrap(last.Result with { ExitCode = 1 })] });
        var task = last.Result.Task;
        foreach (var plan in new[]
        {
            task.Plan with { Driver = new(Protocol.Digest("changed"), Driver.Size) },
            task.Plan with { Release = new(Protocol.Digest("other"), Mod.Size) },
            task.Plan with { BatchId = Guid.NewGuid().ToString("N") },
            task.Plan with { RuntimeSha256 = Protocol.Digest("runtime") }
        })
        {
            var changed = task with { Plan = plan, PlanId = Protocol.Digest(plan) };
            Reject(receipt with { Sessions = [first, Wrap(last.Result with { Task = changed })] });
        }
        Assert.Throws<InvalidDataException>(() => MatrixForge.Verify(item, Challenge, Encode(receipt), "PARTIAL", fingerprint));
    }

    [Fact]
    public void OfflineReplayRequiresActualMatchingArchivesEvenForValidAggregateReceipts()
    {
        var receipt = Sample(Single);
        void Replay() => MatrixForge.Replay(root.FullName, Single, Challenge, Encode(receipt), "PASS",
            Protocol.Digest(receipt.Profile));
        Assert.Throws<InvalidDataException>(Replay);
        var result = receipt.Sessions[0].Result;
        var dir = root.CreateSubdirectory(Path.Combine("matrix-forge", "instances", result.Task.RunId));
        File.WriteAllText(Path.Combine(dir.FullName, "result.json"), Protocol.Encode(result));
        File.WriteAllBytes(ProofBundle.Package(dir.FullName), [1, 2, 3]);
        Assert.Throws<InvalidDataException>(Replay);
    }

    [Fact]
    public async Task NeverClaimsAnAddonOrAdjacentBuildAndDoesNotCreateServerConsent()
    {
        Assert.True(MatrixForge.Supports(Single));
        Assert.True(MatrixForge.Supports(Network));
        Assert.False(MatrixForge.Supports(Network with { Build = "47.4.31" }));
        Assert.False(MatrixForge.Supports(Network with { ClientBuild = "47.4.31" }));
        Assert.False(MatrixForge.Supports(Network with { Kind = "hybrid" }));
        Assert.False(MatrixForge.Supports(Single with { Controls = ["G1"] }));
        Assert.False(MatrixForge.Supports(Single with { Case = "K01" }));
        var driver = new MatrixForge(root.FullName, Path.Combine(root.FullName, "missing.json"));
        Assert.Null(driver.Fingerprint(Single));
        await using var host = new RunnerHost(Path.Combine(root.FullName, "data"), deferController: true)
            { AllowClient = true, AllowNetwork = true, AllowServer = true };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => driver.RunAsync(host, Network, Challenge, default));
        Assert.False(File.Exists(Path.Combine(host.DataDir, "eula.json")));
        Assert.False(Directory.Exists(Path.Combine(host.DataDir, "matrix-forge")));
    }
}
