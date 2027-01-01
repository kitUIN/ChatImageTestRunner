using Runner.Minecraft;

namespace Runner.Tests;

public sealed class MinecraftTests
{
    [Fact]
    public void EmbeddedLockPinsSafePathsSizesAndDigests()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sizes = new Dictionary<string, long>();
        Assert.Matches("^[0-9a-f]{64}$", ForgeRuntime.LockSha256);
        foreach (var file in ForgeRuntime.Files)
        {
            Assert.True(paths.Add(file.Path), file.Path);
            Assert.Matches("^(java|libraries|assets)/[a-zA-Z0-9._+/-]+$", file.Path);
            Assert.DoesNotContain(file.Path.Split('/'), segment => segment is "" or "." or "..");
            Assert.Matches("^[0-9a-f]{64}$", file.Sha256);
            Assert.InRange(file.Size, 1L, 128L * 1024 * 1024);
            if (!sizes.TryAdd(file.Sha256, file.Size)) Assert.Equal(sizes[file.Sha256], file.Size);
        }
        Assert.Contains("java/bin/java.exe", paths);
        Assert.Contains("java/bin/server/jvm.dll", paths);
        Assert.Contains("java/lib/modules", paths);
        Assert.Contains("assets/indexes/5.json", paths);
        Assert.Contains("libraries/net/minecraftforge/forge/1.20.1-47.4.32/forge-1.20.1-47.4.32-client.jar", paths);
        Assert.Contains(paths, path => path.EndsWith("-natives-windows.jar", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancelledJobNeverCreatesAnInstance()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ForgeRuntime.LaunchAsync("", "", "", "", "", cancellation.Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReusedInstanceAndMismatchedModsAreRejectedBeforeJavaStarts(bool badRelease)
    {
        if (!OperatingSystem.IsWindows() ||
            System.Runtime.InteropServices.RuntimeInformation.OSArchitecture != System.Runtime.InteropServices.Architecture.X64)
            return;
        var root = Directory.CreateTempSubdirectory("ForgeTests-");
        try
        {
            var evidence = root.CreateSubdirectory("20261229-101111-abcdef01");
            var jar = Path.Combine(root.FullName, "release.jar");
            File.WriteAllText(jar, "tampered");
            string digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(jar)));
            Task<int> Start() => ForgeRuntime.LaunchAsync(root.FullName, jar, jar, badRelease ? new string('0', 64) : digest,
                evidence.FullName, CancellationToken.None, new string('0', 64));
            var failure = await Assert.ThrowsAsync<InvalidDataException>(Start);
            Assert.Contains(badRelease ? "ChatImage-release.jar" : "chatimage-test-forge-1.20.1.jar", failure.Message);
            await Assert.ThrowsAsync<InvalidDataException>(Start);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
