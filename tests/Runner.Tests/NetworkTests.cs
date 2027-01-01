using System.Net;
using System.Security.Cryptography;
using Runner.Network;

namespace Runner.Tests;

public sealed class NetworkTests : IDisposable
{
    private const string Loopback = "https://127.0.0.1:0";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("RunnerNetwork-");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private CancellationToken Ct => _timeout.Token;
    private string Controller => Path.Combine(_root.FullName, "controller");
    private string Worker => Path.Combine(_root.FullName, "worker");

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Handler : INodeHandler
    {
        public string? Owner;
        public string? File;
        public string? Hash;
        public Task<string> ExchangeAsync(string deviceId, string message, CancellationToken ct) =>
            Task.FromResult(deviceId + ":" + message);
        public string? FindFile(string deviceId, string sha256) =>
            deviceId == Owner && sha256 == Hash ? File : null;
    }

    [Fact]
    public async Task PairingChecksPinExpiryAndSingleUse()
    {
        var clock = new Clock();
        await using var server = new NodeServer(Controller, new Handler(), clock);
        await server.StartAsync(Loopback, Ct);
        await using var worker = new NodeClient(Worker);
        var expired = server.CreatePairingCode();
        clock.Now += TimeSpan.FromMinutes(5);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            worker.PairAsync(server.Address, server.Fingerprint, expired, "Worker", Ct));
        var code = server.CreatePairingCode();
        await Assert.ThrowsAsync<HttpRequestException>(() =>
            worker.PairAsync(server.Address, new string('0', 64), code, "Worker", Ct));
        Assert.False(worker.IsPaired);
        Assert.Empty(server.Devices);
        await worker.PairAsync(server.Address, server.Fingerprint.ToLowerInvariant(), code, "游戏机", Ct);
        Assert.Equal(new PairedDevice(worker.DeviceId, "游戏机"), Assert.Single(server.Devices));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            worker.PairAsync(server.Address, server.Fingerprint, code, "Second", Ct));
        Assert.Single(server.Devices);
    }

    [Fact]
    public async Task ConcurrentPairingAllowsOnlyOneWorker()
    {
        await using var server = new NodeServer(Controller, new Handler());
        await server.StartAsync(Loopback, Ct);
        var code = server.CreatePairingCode();
        await using var first = new NodeClient(Worker);
        await using var second = new NodeClient(Path.Combine(_root.FullName, "second"));
        async Task<bool> TryPairAsync(NodeClient client)
        {
            try
            {
                await client.PairAsync(server.Address, server.Fingerprint, code, "Node", Ct);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
        Assert.Single(await Task.WhenAll(TryPairAsync(first), TryPairAsync(second)), paired => paired);
        var winner = Assert.Single(new[] { first, second }, client => client.IsPaired);
        Assert.Equal(Assert.Single(server.Devices).Id, winner.DeviceId);
    }

    [Fact]
    public async Task RunningWorkerReconnectsAfterControllerRestart()
    {
        await using var worker = new NodeClient(Worker);
        var handler = new Handler();
        await using (var original = new NodeServer(Controller, handler))
        {
            await original.StartAsync(Loopback, Ct);
            await worker.PairAsync(original.Address, original.Fingerprint, original.CreatePairingCode(), "Node", Ct);
            Assert.Equal(worker.DeviceId + ":before", await worker.ExchangeAsync("before", Ct));
        }
        await using var restarted = new NodeServer(Controller, handler);
        await restarted.StartAsync(worker.Address, Ct);
        await worker.ConnectAsync(Ct);
        Assert.Equal(worker.DeviceId + ":after", await worker.ExchangeAsync("after", Ct));
    }

    [Fact]
    public async Task CredentialSurvivesRestartButRevocationStopsEstablishedConnection()
    {
        var handler = new Handler();
        string address, id, pin;
        await using (var server = new NodeServer(Controller, handler))
        {
            await server.StartAsync(Loopback, Ct);
            (address, pin) = (server.Address, server.Fingerprint);
            await using var worker = new NodeClient(Worker);
            await worker.PairAsync(address, pin, server.CreatePairingCode(), "Node", Ct);
            id = worker.DeviceId;
            await worker.ConnectAsync(Ct);
            Assert.Equal(id + ":join", await worker.ExchangeAsync("join", Ct));
        }

        await using (var server = new NodeServer(Controller, handler))
        {
            await server.StartAsync(address, Ct);
            Assert.Equal(pin, server.Fingerprint);
            Assert.Equal(id, Assert.Single(server.Devices).Id);
            await using var worker = new NodeClient(Worker);
            Assert.True(worker.IsPaired);
            Assert.Equal(id, worker.DeviceId);
            var evidence = Convert.ToBase64String(RandomNumberGenerator.GetBytes(1024 * 1024));
            Assert.Equal(id + ":" + evidence, await worker.ExchangeAsync(evidence, Ct));
            await Assert.ThrowsAsync<InvalidDataException>(() => worker.ExchangeAsync(new string('a', 4194305), Ct));

            server.Revoke(id);
            Assert.Empty(server.Devices);
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => worker.DownloadAsync(new string('a', 64), 0, Ct));
            Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
            await Assert.ThrowsAnyAsync<Exception>(() => worker.ExchangeAsync("after-revoke", Ct));
            Assert.False(Ct.IsCancellationRequested);
        }
        await using var restarted = new NodeServer(Controller, handler);
        Assert.Empty(restarted.Devices);
    }

    [Fact]
    public async Task DownloadUsesVerifiedRangeAndDeviceScope()
    {
        var data = RandomNumberGenerator.GetBytes(16384);
        var path = Path.Combine(_root.FullName, "artifact");
        await File.WriteAllBytesAsync(path, data, Ct);
        var sha = Convert.ToHexStringLower(SHA256.HashData(data));
        var handler = new Handler { File = path, Hash = sha };
        await using var server = new NodeServer(Controller, handler);
        await server.StartAsync(Loopback, Ct);
        await using var worker = new NodeClient(Worker);
        await worker.PairAsync(server.Address, server.Fingerprint, server.CreatePairingCode(), "First", Ct);
        handler.Owner = worker.DeviceId;
        await using var second = new NodeClient(Path.Combine(_root.FullName, "second"));
        await second.PairAsync(server.Address, server.Fingerprint, server.CreatePairingCode(), "Second", Ct);
        var denied = await Assert.ThrowsAsync<HttpRequestException>(() => second.DownloadAsync(sha, 0, Ct));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        await Assert.ThrowsAsync<ArgumentException>(() => worker.DownloadAsync("../file", 0, Ct));
        foreach (var offset in new[] { 0, 5123 })
        {
            await using var source = await worker.DownloadAsync(sha, offset, Ct);
            using var result = new MemoryStream();
            await source.CopyToAsync(result, Ct);
            Assert.Equal(data[offset..], result.ToArray());
        }
        var invalid = await Assert.ThrowsAsync<HttpRequestException>(() => worker.DownloadAsync(sha, data.Length, Ct));
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, invalid.StatusCode);
    }

    public void Dispose()
    {
        _timeout.Dispose();
        _root.Delete(recursive: true);
    }
}
