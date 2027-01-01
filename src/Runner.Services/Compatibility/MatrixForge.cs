using System.Text.Json;
using Runner.Build;
using Runner.Core;
using Runner.Minecraft;
using Runner.Multiplayer;
using Runner.Reporting;
using Runner.Testing;
using Runner.Worker;

namespace Runner.Services.Compatibility;

// Only the unmodified Forge baseline is served by the built-in smoke driver.
// A K case must prove its own add-on behaviour and cannot use these results.
internal sealed class MatrixForge(string project, string manifest)
{
    private sealed record Inputs(Release Release, DriverProject Driver, string Jdk,
        IReadOnlyDictionary<string, string> Client);

    internal sealed record Profile(string DriverInputs, Artifact Release, string Core, string ClientLock,
        string? ServerLock, bool RequireBookChecks);
    internal sealed record Session(BootResult Result, string Digest);
    internal sealed record Receipt(string Status, string ItemHash, string Challenge, Profile Profile, Session[] Sessions);

    private readonly Lazy<Inputs> inputs = new(() => Inspect(Path.GetFullPath(project), Path.GetFullPath(manifest)));
    private readonly Lazy<IReadOnlyDictionary<string, string>> server = new(() => ServerRuntime.LocateSources(project));
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidDataException(message);
    }

    private static bool ValidChallenge(string challenge) =>
        Guid.TryParseExact(challenge, "N", out var id) && id != Guid.Empty && challenge == id.ToString("N");

    internal static bool Supports(MatrixItem item) =>
        item is { Kind: "native", Minecraft: "1.20.1", Server: "Forge", Build: "47.4.32",
            ClientLoader: "Forge", ClientBuild: "47.4.32", Platform: "Forge", Blocker: null,
            Jars: [var jar], JarHashes: [var sha], Controls.Length: 0 } &&
        item.Client == item.PlanId && item.Id == $"{item.PlanId}.{item.Case}.{item.Client}" &&
        jar.EndsWith("+1.20.1+forge.jar", StringComparison.Ordinal) && Protocol.IsSha(sha) &&
        item is { Case: "single", Layer: "L2", Deployment: "client", Checks: ["boot", "world", "chat", "media", "gif"] }
            or { Case: "network", Layer: "L4", Deployment: "mod", Checks: ["N01", "N02", "N03", "N04", "N05"] };

    private static Inputs Inspect(string root, string path)
    {
        // ForgeBuild.PrepareAsync ordinarily reads ChatImage-jar. The matrix may be
        // testing a different distribution, so capture the selected release explicitly.
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent) ForgeArtifacts.NoLink(dir.FullName);
        var version = ForgeArtifacts.Version(root, "version.txt");
        Require(Path.GetFileName(path) == $"ChatImage-{version}-builds.json", "Forge 驱动需要项目对应的发行清单");
        var release = ForgeArtifacts.ReadRelease(root, Path.GetDirectoryName(path)!);
        var jdk = Gradle.Jdk17();
        var driver = DriverProject.Capture(root, release, jdk, null);
        Require(!driver.BootOnly, "所选成品仅有启动驱动");
        var sources = ForgeRuntime.LocateSources(root);
        Require(ForgeRuntime.Files.All(f => sources.ContainsKey(f.Sha256)), "缺少已锁定的 Forge 客户端依赖");
        return new(release, driver, jdk, sources);
    }

    private Profile Capture(MatrixItem item)
    {
        Require(Supports(item), "内建 Forge 驱动不支持此矩阵分项");
        var source = inputs.Value;
        var mod = source.Release;
        Require(item.Jars[0] == mod.File && item.JarHashes[0] == mod.Sha256, "Forge 成品与矩阵不符");
        if (item.Case == "network")
            Require(ServerRuntime.Files.All(f => server.Value.ContainsKey(f.Sha256)), "缺少已锁定的 Forge 专服依赖");
        var smoke = source.Driver.Files["src/main/java/chatimage/tests/ChatImageSmoke.java"];
        return new(source.Driver.Key, new(mod.Sha256, mod.Jar.Length), mod.CoreSha256, ForgeRuntime.LockSha256,
            item.Case == "network" ? ServerRuntime.LockSha256 : null,
            smoke.AsSpan().IndexOf("tellraw book show_text confirmation passed"u8) >= 0);
    }

    public string? Fingerprint(MatrixItem item)
    {
        if (!Supports(item)) return null;
        try { return Protocol.Digest(Capture(item)); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException
            or KeyNotFoundException or UnauthorizedAccessException or FormatException or JsonException
            or NotSupportedException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private static string[] Sessions(MatrixItem item) => Reports.Plan("full", item.Checks).Sessions
        .Select(s => string.Join(',', s.Cases)).ToArray();

    internal static Assignment Assign(MatrixItem item, string challenge, Profile profile, Artifact driver,
        string session, string run)
    {
        var plan = new BootPlan(Protocol.SessionTarget, profile.ClientLock, profile.Release, driver, profile.Core,
            session, challenge, profile.ServerLock, profile.RequireBookChecks && session.Split(',').Contains("chat"));
        var job = Protocol.Digest(new { challenge, item.Id, session })[..32];
        return new(job, "local", run, 1, plan, Protocol.Digest(plan));
    }

    public async Task<byte[]> RunAsync(RunnerHost host, MatrixItem item, string challenge, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!MatrixRuntime.Authorized(host, item)) throw new UnauthorizedAccessException("本机未授权此 Forge 分项");
        Require(ValidChallenge(challenge), "Forge 租约无效");
        var profile = Capture(item);
        var source = inputs.Value;
        string root = Path.Combine(host.DataDir, "matrix-forge");
        string build = Path.Combine(root, "build");
        string relative = Path.GetRelativePath(Path.GetFullPath(project), build);
        Require(Path.IsPathRooted(relative) || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal),
            "Forge 驱动缓存必须位于源项目之外");
        for (var dir = new DirectoryInfo(build); dir != null; dir = dir.Parent) ForgeArtifacts.NoLink(dir.FullName);
        // Preflight is read-only. Compilation, if necessary, uses the frozen driver
        // inputs including the exact release JAR, core and JDK captured at registration.
        Require(DriverProject.Capture(Path.GetFullPath(project), source.Release, source.Jdk, null).Key == source.Driver.Key,
            "Forge 驱动或 JDK 构建输入已变化");
        var prepared = await ForgeBuild.PrepareDriverAsync(build, source.Jdk, source.Release, source.Driver, null, ct);
        Require(!prepared.BootOnly && prepared.ReleaseSha256 == profile.Release.Sha256 && prepared.CoreSha256 == profile.Core &&
            prepared.RequireBookChecks == profile.RequireBookChecks,
            "Forge 驱动与所选发行成品不匹配");
        var files = new Dictionary<string, string>(source.Client)
        {
            [prepared.ReleaseSha256] = prepared.ReleasePath,
            [prepared.DriverSha256] = prepared.DriverPath
        };
        if (profile.ServerLock != null)
            foreach (var file in server.Value) files[file.Key] = file.Value;
        var local = new LocalFiles(files);
        var driver = new Artifact(prepared.DriverSha256, new FileInfo(prepared.DriverPath).Length);
        var executor = new BootExecutor(root)
        {
            AllowClient = () => host.AllowClient, AllowServer = () => host.AllowServer,
            AllowNetwork = () => host.AllowNetwork, HasConsent = () => host.EulaAccepted
        };
        var sessions = new List<Session>();
        foreach (string name in Sessions(item))
        {
            ct.ThrowIfCancellationRequested();
            if (!MatrixRuntime.Authorized(host, item)) throw new UnauthorizedAccessException("本机 Forge 授权已撤销");
            var task = Assign(item, challenge, profile, driver, name, Protocol.RunId());
            var result = await executor.ExecuteAsync(task, task.Node, () => host.MemoryLimitMb, local,
                step => Console.Error.WriteLine($"{item.Id} {task.RunId} {step}"), ct);
            string dir = Path.Combine(root, "instances", task.RunId);
            await File.WriteAllTextAsync(Path.Combine(dir, "result.json"), Protocol.Encode(result), ct);
            Require(result.Task == task && result.ExitCode == 0 && result.Failure == null,
                $"Forge 会话 {name} 未正常结束，实例 {task.RunId}");
            var session = new Session(result, Protocol.Digest(result));
            ReplaySession(dir, session);
            sessions.Add(session);
        }
        var receipt = new Receipt("PASS", Protocol.Digest(item), challenge, profile, sessions.ToArray());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, Protocol.Json);
        Verify(item, challenge, bytes, receipt.Status, Protocol.Digest(profile));
        return bytes;
    }

    public static void Verify(MatrixItem item, string challenge, byte[] bytes, string status, string fingerprint) =>
        ReadReceipt(item, challenge, bytes, status, fingerprint);

    private static Receipt ReadReceipt(MatrixItem item, string challenge, byte[] bytes, string status, string fingerprint)
    {
        Require(Supports(item) && status == "PASS" && bytes.Length is > 0 and <= 65536 &&
            ValidChallenge(challenge), "Forge 分项、状态或租约无效");
        Receipt receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<Receipt>(bytes, Protocol.Json)
                ?? throw new InvalidDataException("Forge 收据为空");
        }
        catch (JsonException ex) { throw new InvalidDataException("Forge 收据格式无效", ex); }
        var profile = receipt.Profile;
        Require(receipt.Status == status && receipt.Challenge == challenge && receipt.ItemHash == Protocol.Digest(item) &&
            Protocol.Digest(profile) == fingerprint && Protocol.IsSha(profile.DriverInputs) && Protocol.IsSha(profile.Core) &&
            profile.Release.Sha256 == item.JarHashes[0] && profile.ClientLock == ForgeRuntime.LockSha256 &&
            profile.ServerLock == (item.Case == "network" ? ServerRuntime.LockSha256 : null), "Forge 收据未绑定本轮环境");
        var expected = Sessions(item);
        Require(receipt.Sessions.Length == expected.Length, "Forge 收据缺少必测会话");
        var runs = new HashSet<string>();
        var bundles = new HashSet<string>();
        Artifact? driver = null;
        foreach (var (session, name) in receipt.Sessions.Zip(expected))
        {
            if (session?.Result is not { ExitCode: 0, Failure: null, Log.Length: 0, Frame.Length: 0, Bundle: { } bundle } result)
                throw new InvalidDataException("Forge 会话未提供正常退出证据");
            var task = result.Task;
            result.CheckFiles();
            task.Validate("local", ForgeRuntime.LockSha256);
            driver ??= task.Plan.Driver;
            Require(ProofBundle.Valid(bundle) && bundles.Add(bundle.Sha256) && runs.Add(task.RunId) &&
                task == Assign(item, challenge, profile, driver, name, task.RunId) &&
                session.Digest == Protocol.Digest(result), "Forge 会话、驱动、证据包或执行次序不匹配");
        }
        return receipt;
    }

    // On the execution node, replay the actual archives and frames, independent of
    // any previous verdict or of the availability of Java or the project checkout.
    public static void Replay(string dataDir, MatrixItem item, string challenge, byte[] bytes, string status, string fingerprint)
    {
        foreach (var session in ReadReceipt(item, challenge, bytes, status, fingerprint).Sessions)
            ReplaySession(Path.Combine(dataDir, "matrix-forge", "instances", session.Result.Task.RunId), session);
    }

    private static void ReplaySession(string dir, Session session)
    {
        string file = Path.Combine(dir, "result.json");
        string zip = ProofBundle.Package(dir);
        foreach (var path in new[] { dir, file, zip }) ForgeArtifacts.NoLink(path);
        Require(new FileInfo(file) is { Exists: true, Length: > 0 and <= 65536 } &&
            Protocol.Digest(Protocol.Decode<BootResult>(File.ReadAllText(file))) == session.Digest, "归档的 Forge 收据已变化");
        Require(new FileInfo(zip) is { Exists: true, Length: > 0 and <= ProofBundle.MaxBytes }, "Forge 证据包缺失或过大");
        var task = session.Result.Task;
        var plan = task.Plan;
        ProofBundle.Extract(zip, dir, session.Result);
        if (plan.IsNetwork) NetworkCases.Verify(dir, task, plan.Cases);
        else if (plan.IsServer) ServerRuntime.Verify(dir, plan.Release.Sha256, plan.Cases);
        else ClientCases.Verify(dir, plan.Release.Sha256, plan.Cases, plan.RequireBookChecks);
    }

    private sealed class LocalFiles(IReadOnlyDictionary<string, string> files) : IWorkSource
    {
        public Task<Reply> ExchangeAsync(Request request, CancellationToken ct) => throw new NotSupportedException();

        public Task<Stream> OpenAsync(string sha256, long offset, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!files.TryGetValue(sha256, out var path)) throw new InvalidDataException("不在本轮依赖锁内");
            var file = File.OpenRead(path);
            file.Position = offset;
            return Task.FromResult<Stream>(file);
        }
    }
}
