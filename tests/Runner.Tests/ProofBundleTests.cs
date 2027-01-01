using System.IO.Compression;
using Runner.Core;
using Runner.Minecraft;
using Runner.Worker;

namespace Runner.Tests;

public sealed class ProofBundleTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("Runner-Proof-");
    private static readonly string Sha = Protocol.Hash("test release"u8);
    private static readonly BootPlan Plan = new(Protocol.SessionTarget, ForgeRuntime.LockSha256,
        new(Sha, 1), new(Protocol.Hash("driver"u8), 2), Sha, "media,gif", Guid.NewGuid().ToString("N"));
    private static Assignment Session() =>
        new(Guid.NewGuid().ToString("N"), "local", Protocol.RunId(), 1, Plan, Protocol.Digest(Plan));

    [Theory]
    [InlineData("../escape.png")]
    [InlineData("data/../../escape.png")]
    [InlineData("payload.cmd")]
    [InlineData("file.png:extra.png")]
    [InlineData("CON.png")]
    [InlineData("foo\\bar.png")]
    [InlineData("FILE-LIST.json")]
    [InlineData("frame.png")]
    public void InvalidExtraEntryCannotEscapeOrBeIgnored(string name)
    {
        string data = root.CreateSubdirectory("worker").FullName;
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(data, "proof")).FullName, "frame.png"), "fixture");
        var session = Session();
        ProofBundle.Pack(data, session, 0, default);
        var file = ProofBundle.Package(data);
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update)) zip.CreateEntry(name);
        var result = BootResult.Create(session, 0, "", []) with { Bundle = ProofBundle.Describe(file) };
        Assert.Throws<InvalidDataException>(() => ProofBundle.Extract(file, Path.Combine(root.FullName, "controller"), result));
        Assert.Empty(root.EnumerateFiles("escape.png", SearchOption.AllDirectories));
    }

    [Fact]
    public void CorrectZipCannotMoveToAnotherRunEvenWhenTheDigestIsReused()
    {
        string data = root.CreateSubdirectory("worker").FullName;
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(data, "proof")).FullName, "frame.png"), "fixture");
        var original = Session();
        var result = BootResult.Create(Session(), 0, "", []) with { Bundle = ProofBundle.Pack(data, original, 0, default) };
        var target = Path.Combine(root.FullName, "controller");
        Assert.Throws<InvalidDataException>(() => ProofBundle.Extract(ProofBundle.Package(data), target, result));
        Assert.False(Directory.Exists(Path.Combine(target,"proof")));
    }

    [Fact]
    public async Task RestartAfterInterruptedProcessConfirmsCleanupBeforePollingForWork()
    {
        var task = Session();
        string journal = Path.Combine(root.FullName, "active-local.json");
        File.WriteAllText(journal, Protocol.Encode(task));
        using var done = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var fake = new RecoverySource(done);
        var agent = new WorkerAgent(root.FullName, new BootExecutor(root.FullName), _ => { });
        await agent.RunAsync(fake, "local", () => true, () => 4096, done.Token);
        Assert.Equal(new[] { "cleaned", "poll" }, fake.Received.Select(r => r.Action));
        Assert.Equal(task, fake.Received[0].Task);
        Assert.False(File.Exists(journal));
    }

    private sealed class RecoverySource(CancellationTokenSource done) : IWorkSource
    {
        public List<Request> Received { get; } = [];
        public Task<Reply> ExchangeAsync(Request request, CancellationToken ct)
        {
            Received.Add(request);
            if (request.Action == "poll") done.Cancel();
            return Task.FromResult(new Reply(request.Action == "poll" ? "wait" : "ack"));
        }
        public Task<Stream> OpenAsync(string sha256, long offset, CancellationToken ct) => throw new InvalidOperationException();
    }

    public void Dispose() => root.Delete(true);
}
