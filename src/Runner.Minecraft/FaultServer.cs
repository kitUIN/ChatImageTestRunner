namespace Runner.Minecraft;

// Scope the additional server-side clock probe to R06. No other server is allowed a second mod.
internal sealed partial record ServerInstance
{
    internal const string FaultDriver = "chatimage-test-forge-1.20.1.jar";
    internal string? FaultDriverSha256 { get; init; }

    private void ValidateFaultDriver()
    {
        if (FaultDriverSha256 == null) return;
        var path = Path.Combine(Root, "mods", FaultDriver);
        ServerRuntime.Require(ReleaseInstalled && ServerRuntime.ValidDigest(FaultDriverSha256) &&
            File.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) &&
            ServerRuntime.Hash(path) == FaultDriverSha256, "专服过期测试驱动摘要不符");
    }
}

public static partial class ServerRuntime
{
    internal static string[] ReadEmptyClasses(string path, string jar)
    {
        Require(!File.Exists(jar) && !Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(jar)!).Any(),
            "降级专服的模组目录应为空");
        bool dedicated = false;
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        while (reader.ReadLine() is { } line)
        {
            if (line.Contains("] net.minecraft.server.dedicated.DedicatedServer source: ", StringComparison.Ordinal))
                dedicated = true;
            Require(!line.Contains("] io.github.kituin.", StringComparison.OrdinalIgnoreCase),
                "降级专服意外加载了 ChatImage");
        }
        Require(dedicated, "缺少降级专服加载记录");
        return [];
    }

    public static async Task<LiveServer> StartFaultAsync(string runtimeRoot, string releaseJar, string releaseHash,
        string driverJar, string driverHash, string evidenceDir, string scenario, bool consent, CancellationToken ct)
    {
        Require(scenario is "R04" or "R06" or "R07", "未知联机异常用例");
        ServerInstance instance;
        if (scenario == "R04")
        {
            instance = ServerInstance.Create(runtimeRoot, releaseJar, new string('0', 64), evidenceDir,
                consent, ct, installRelease: false);
        }
        else
        {
            instance = ServerInstance.Create(runtimeRoot, releaseJar, releaseHash, evidenceDir, consent, ct);
            if (scenario == "R06")
            {
                instance = instance with { FaultDriverSha256 = driverHash };
                File.Copy(driverJar, Path.Combine(instance.Root, "mods", ServerInstance.FaultDriver));
                File.WriteAllText(Path.Combine(instance.Root, "ci-expiry-enabled"), instance.RunId);
            }
        }
        return await LiveServer.OpenAsync(instance, "network", null, ct);
    }

    public static (string World, int Port, string[] Messages) VerifyFault(string evidenceDir, string releaseHash, string scenario)
    {
        Require(scenario is "R04" or "R06" or "R07", "未知联机异常用例");
        string run = Path.GetFileName(Path.TrimEndingDirectorySeparator(evidenceDir));
        Require(ValidId(run) && ValidDigest(releaseHash), "无效的运行或成品编号");
        var proof = ReadProof(evidenceDir, "network");
        bool empty = scenario == "R04";
        CheckProof(proof, run, empty ? new string('0', 64) : releaseHash, "network", emptyServer: empty);
        var rosters = proof.Events[7..^3];
        Require(rosters.Length == 1 && Players(rosters[0].Text).SequenceEqual(["ChatImageA", "ChatImageB"]) &&
            proof.Chat.Length >= 2 && rosters[0].Line < proof.Chat[0].Line, "缺少聊天前双端同时在线的证明");
        return (proof.World, proof.Port, proof.Chat.Select(c => c.Role + "-" + c.Sha256).ToArray());
    }
}
