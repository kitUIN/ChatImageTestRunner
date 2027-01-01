using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Runner.Network;

namespace Runner.Tests;

public sealed class NetworkUploadTests : IAsyncLifetime
{
    private const string Run = "20261229-160530-01234567";
    private const string Job = "dfd81f9af9ed4192b63bcecf5d61c1af";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("RunnerUpload-");
    private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
    private CancellationToken Ct => _timeout.Token;
    private string Controller => Path.Combine(_root.FullName, "controller");
    private string Source => Path.Combine(_root.FullName, "evidence.zip");
    private string Destination => _handler.Destination(_digest);
    private string _digest = "";
    private readonly Handler _handler;
    private NodeServer _server;
    private readonly NodeClient _worker;

    private sealed class Handler(string directory) : INodeHandler
    {
        public string? Owner;
        public Action? Check;
        public string Destination(string digest) => Path.Combine(directory, digest + ".zip");
        public Task<string> ExchangeAsync(string deviceId, string message, CancellationToken ct) =>
            throw new NotSupportedException();
        public string? FindFile(string deviceId, string sha256) => null;
        public string? UploadPath(string deviceId, string jobId, string runId, string sha256, long size)
        {
            if (deviceId != Owner || jobId != Job || runId != Run) return null;
            Check?.Invoke();
            return Destination(sha256);
        }
    }

    public NetworkUploadTests()
    {
        _handler = new Handler(Path.Combine(Controller, "incoming"));
        _server = new NodeServer(Controller, _handler);
        _worker = new NodeClient(Path.Combine(_root.FullName, "worker"));
    }

    public async Task InitializeAsync()
    {
        await _server.StartAsync("https://127.0.0.1:0", Ct);
        await _worker.PairAsync(_server.Address, _server.Fingerprint, _server.CreatePairingCode(), "Uploader", Ct);
        _handler.Owner = _worker.DeviceId;
        using (var archive = ZipFile.Open(Source, ZipArchiveMode.Create))
        {
            using var entry = archive.CreateEntry("frames.bin", CompressionLevel.NoCompression).Open();
            await entry.WriteAsync(RandomNumberGenerator.GetBytes(5 * 1024 * 1024 + 97), Ct);
        }
        await using var source = File.OpenRead(Source);
        _digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(source, Ct));
    }

    private Task Upload() => _worker.UploadAsync(Job, Run, _digest, Source, Ct);

    private void VerifyComplete()
    {
        Assert.False(File.Exists(Destination + ".part"));
        using var result = File.OpenRead(Destination);
        Assert.Equal(_digest, Convert.ToHexStringLower(SHA256.HashData(result)));
    }

    [Fact]
    public async Task ConcurrentAndRepeatedUploadsCommitOneVerifiedArchive()
    {
        await Task.WhenAll(Upload(), Upload());
        using var locked = File.OpenRead(Destination);
        await Upload();
        VerifyComplete();
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Destination)!));
    }

    [Fact]
    public async Task LostConnectionResumesFromPreviousChunkAfterControllerRestart()
    {
        var part = Destination + ".part";
        var checkpoint = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        _handler.Check = () =>
        {
            if (File.Exists(part) && checkpoint.TrySetResult())
                release.Wait(Ct);
        };
        var upload = Upload();
        await checkpoint.Task.WaitAsync(Ct);
        Assert.False(File.Exists(Destination));
        Assert.Equal(1024 * 1024, new FileInfo(part).Length);
        var stopping = _server.DisposeAsync().AsTask();
        release.Set();
        await stopping;
        _server = new NodeServer(Controller, _handler);
        await _server.StartAsync(_worker.Address, Ct);
        await upload;
        VerifyComplete();
    }

    [Fact]
    public async Task RevocationInterruptsTransferBeforePublication()
    {
        _handler.Check = () =>
        {
            if (File.Exists(Destination + ".part"))
                _server.Revoke(_worker.DeviceId);
        };
        var rejected = await Assert.ThrowsAsync<HttpRequestException>(Upload);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Empty(_server.Devices);
        Assert.False(File.Exists(Destination));
    }

    [Fact]
    public async Task OnlyLeaseHolderMayUploadAndBadIdentifierOrLocalDigestIsRejected()
    {
        await using var other = new NodeClient(Path.Combine(_root.FullName, "other"));
        await other.PairAsync(_server.Address, _server.Fingerprint, _server.CreatePairingCode(), "Other", Ct);
        var denied = await Assert.ThrowsAsync<HttpRequestException>(() => other.UploadAsync(Job, Run, _digest, Source, Ct));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        await Assert.ThrowsAsync<ArgumentException>(() => _worker.UploadAsync(Job, "../escape", _digest, Source, Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => _worker.UploadAsync(Job, Run, new string('a', 64), Source, Ct));
        Assert.False(File.Exists(Destination));
        Assert.False(File.Exists(Destination + ".part"));
    }

    [Fact]
    public async Task RejectsUnauthorizedOverLimitGapsAndCorruptionOnTheWire()
    {
        using var http = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                cert?.GetCertHashString(HashAlgorithmName.SHA256) == _server.Fingerprint
        }) { BaseAddress = new Uri(_server.Address) };
        var data = RandomNumberGenerator.GetBytes(4096);
        var sha = Convert.ToHexStringLower(SHA256.HashData(data));
        var route = $"/v1/evidence/{Job}/{Run}/{sha}/";
        using (var denied = await http.SendAsync(new(HttpMethod.Head, route + data.Length), Ct))
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var pairing = await http.PostAsJsonAsync("/v1/pair", new { name = "Range", code = _server.CreatePairingCode() }, Ct);
        var identity = await pairing.Content.ReadFromJsonAsync<JsonElement>(Ct);
        _handler.Owner = identity.GetProperty("id").GetString();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", identity.GetProperty("token").GetString());

        async Task<HttpStatusCode> Put(byte[] bytes, long offset, long length, string? url = null)
        {
            using var content = new ByteArrayContent(bytes);
            content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + bytes.Length - 1, length);
            using var result = await http.PutAsync(url ?? route + data.Length, content, Ct);
            return result.StatusCode;
        }
        using (var excessive = await http.SendAsync(new(HttpMethod.Head, route + (512L * 1024 * 1024 + 1)), Ct))
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, excessive.StatusCode);
        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, await Put(data, 0, data.Length + 1));
        Assert.Equal(HttpStatusCode.Conflict, await Put(data[512..], 512, data.Length));
        Assert.Equal(HttpStatusCode.NoContent, await Put(data[..512], 0, data.Length));
        using (var offset = await http.SendAsync(new(HttpMethod.Head, route + data.Length), Ct))
            Assert.Equal("512", Assert.Single(offset.Headers.GetValues("Upload-Offset")));
        var changed = route.Replace(sha, new string('a', 64)) + data.Length;
        Assert.Equal(HttpStatusCode.Conflict, await Put(data, 0, data.Length, changed));
        var corrupted = data[512..];
        corrupted[0] ^= 1;
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Put(corrupted, 512, data.Length));
        Assert.False(File.Exists(_handler.Destination(sha)));
        Assert.False(File.Exists(_handler.Destination(sha) + ".part"));
        Assert.Equal(HttpStatusCode.NoContent, await Put(data, 0, data.Length));
        Assert.Equal(data, await File.ReadAllBytesAsync(_handler.Destination(sha), Ct));
    }

    public async Task DisposeAsync()
    {
        await _worker.DisposeAsync();
        await _server.DisposeAsync();
        _timeout.Dispose();
        _root.Delete(recursive: true);
    }
}
