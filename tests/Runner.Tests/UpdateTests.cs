using System.Security.Cryptography;
using Runner.Services;

namespace Runner.Tests;

public sealed class UpdateTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("RunnerUpdate-");
    private string Data => Path.Combine(_root.FullName, "local data");
    private string Input => Path.Combine(_root.FullName, "offline update.exe");

    [Theory]
    [InlineData("")]
    [InlineData("abcd")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaag")]
    public async Task RequiresAnIndependentSha256BeforeOpeningTheInstaller(string digest)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OfflineUpdate.StageAsync(Data, Input, digest, CancellationToken.None));
        Assert.False(Directory.Exists(Data));
    }

    [Fact]
    public async Task MatchingHashAloneDoesNotMakeAnExecutableAValidUpdate()
    {
        byte[] bytes = [0x4d, 0x5a, 0, 1, 2, 3];
        await File.WriteAllBytesAsync(Input, bytes);
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OfflineUpdate.StageAsync(Data, Input, digest, CancellationToken.None));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(Input));
        Assert.False(OfflineUpdate.CanRollback(Data));
    }

    [Fact]
    public async Task RejectsNonlocalSourcesAndCancellationDoesNotStageAnything()
    {
        var digest = new string('0', 64);
        if (OperatingSystem.IsWindows())
            await Assert.ThrowsAsync<ArgumentException>(() =>
                OfflineUpdate.StageAsync(Data, @"\\server\share\update.exe", digest, CancellationToken.None));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            OfflineUpdate.StageAsync(Data, Input, digest, new CancellationToken(canceled: true)));
        Assert.False(Directory.Exists(Data));
    }

    [Fact]
    public void MalformedHelperInvocationFailsClosedAndOtherCommandsPassThrough()
    {
        Assert.False(OfflineUpdate.TryRunHelper(["status"], out _));
        Assert.True(OfflineUpdate.TryRunHelper(["--runner-update-helper", Data], out var exit));
        Assert.NotEqual(0, exit);
        Assert.False(Directory.Exists(Data));
    }

    // Publishing is intentionally separate from the offline test suite. Exercise the actual
    // self-contained PE when available, copying it away from the installation before use.
    private static readonly string Published = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "../../../../../artifacts/win-x64/Cli/Runner.Cli.exe"));

    private sealed class PublishedRunnerFactAttribute : FactAttribute
    {
        public PublishedRunnerFactAttribute()
        {
            if (!OperatingSystem.IsWindows() || !File.Exists(Published))
                Skip = "Requires the Windows x64 CLI produced by tools/Publish.ps1.";
        }
    }

    [PublishedRunnerFact]
    public async Task StagesVerifiedCopyAndBadFollowUpCannotReplaceIt()
    {
        File.Copy(Published, Input);
        string digest;
        await using (var input = File.OpenRead(Input))
            digest = Convert.ToHexString(await SHA256.HashDataAsync(input));
        var output = await OfflineUpdate.StageAsync(Data, Input, digest, CancellationToken.None);
        Assert.NotEqual(Input, output);
        Assert.StartsWith(Data + Path.DirectorySeparatorChar, output);
        await File.AppendAllTextAsync(Input, "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            OfflineUpdate.StageAsync(Data, Input, digest, CancellationToken.None));
        await using var staged = File.OpenRead(output);
        Assert.Equal(digest, Convert.ToHexString(await SHA256.HashDataAsync(staged)));
        Assert.Empty(Directory.GetFiles(Data, "*.tmp", SearchOption.AllDirectories));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
