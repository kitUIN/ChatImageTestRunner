using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;

namespace Runner.Network;

public sealed class NodeClient : IAsyncDisposable
{
    private sealed record Credential(string Address, string Fingerprint, string Id, string Token);

    private readonly LocalStore _store;
    private readonly SemaphoreSlim _connect = new(1, 1);
    private Credential? _credential;
    private HttpClient? _http;
    private HubConnection? _hub;

    public bool IsPaired => _credential is not null;
    public string DeviceId => _credential?.Id ?? "";
    public string Address => _credential?.Address ?? "";
    public string Fingerprint => _credential?.Fingerprint ?? "";

    public NodeClient(string stateDir)
    {
        _store = new LocalStore(stateDir, "worker");
        if (_store.Read<Credential>() is { } saved)
            UseCredential(saved);
    }

    private static bool Pinned(X509Certificate? certificate, string fingerprint) =>
        certificate is X509Certificate2 peer && peer.NotBefore <= DateTime.Now && peer.NotAfter >= DateTime.Now
        && peer.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint;

    private static HttpClient OpenHttp(Uri address, string fingerprint) => new(new HttpClientHandler
    {
        UseProxy = false,
        UseCookies = false,
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (_, cert, _, _) => Pinned(cert, fingerprint)
    })
    {
        BaseAddress = address,
        Timeout = TimeSpan.FromSeconds(30),
        MaxResponseContentBufferSize = 4096
    };

    private void UseCredential(Credential credential)
    {
        _credential = credential;
        _http = OpenHttp(Protocol.Endpoint(credential.Address), credential.Fingerprint);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", credential.Token);
    }

    public async Task PairAsync(string address, string fingerprint, string code, string name, CancellationToken ct)
    {
        var endpoint = Protocol.Endpoint(address);
        var pin = fingerprint.Replace(":", "").Replace(" ", "").Trim().ToUpperInvariant();
        if (!Protocol.IsDigest(pin))
            throw new ArgumentException("Expected a SHA-256 certificate fingerprint.", nameof(fingerprint));
        using var client = OpenHttp(endpoint, pin);
        using var response = await client.PostAsJsonAsync(Protocol.Pair, new PairRequest(code.Trim(), name), ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new UnauthorizedAccessException("Pairing code is invalid, expired or already used.");
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<PairResponse>(ct);
        if (result is null || !Guid.TryParseExact(result.Id, "N", out _) || !Protocol.IsDigest(result.Token))
            throw new InvalidDataException("Invalid device credential.");
        var credential = new Credential(endpoint.GetLeftPart(UriPartial.Authority), pin, result.Id, result.Token);
        await _connect.WaitAsync(ct);
        try
        {
            _store.Write(credential);
            if (_hub is not null)
                await _hub.DisposeAsync();
            _hub = null;
            _http?.Dispose();
            UseCredential(credential);
        }
        finally
        {
            _connect.Release();
        }
    }

    private static HubConnection CreateHub(Credential credential) => new HubConnectionBuilder()
        .WithUrl(credential.Address + Protocol.Control, options =>
        {
            options.Transports = HttpTransportType.WebSockets;
            options.SkipNegotiation = true;
            options.ApplicationMaxBufferSize = Protocol.WireLimit;
            options.TransportMaxBufferSize = Protocol.WireLimit;
            options.AccessTokenProvider = () => Task.FromResult<string?>(credential.Token);
            options.WebSocketConfiguration = socket =>
            {
                socket.Proxy = null;
                socket.RemoteCertificateValidationCallback = (_, cert, _, _) => Pinned(cert, credential.Fingerprint);
            };
        })
        .Build();

    public async Task ConnectAsync(CancellationToken ct)
    {
        await _connect.WaitAsync(ct);
        try
        {
            _hub ??= CreateHub(_credential ?? throw new InvalidOperationException("Pair with a controller first."));
            if (_hub.State == HubConnectionState.Disconnected)
                await _hub.StartAsync(ct);
        }
        finally
        {
            _connect.Release();
        }
    }

    public async Task<string> ExchangeAsync(string message, CancellationToken ct)
    {
        Protocol.CheckSize(message);
        await ConnectAsync(ct);
        var result = await _hub!.InvokeAsync<string>(nameof(NodeHub.Exchange), message, ct);
        Protocol.CheckSize(result);
        return result;
    }

    public Task UploadAsync(string jobId, string runId, string sha256, string path, CancellationToken ct) =>
        EvidenceUpload.SendAsync(_http ?? throw new InvalidOperationException("Pair with a controller first."),
            jobId, runId, sha256, path, ct);

    public async Task<Stream> DownloadAsync(string sha256, long offset, CancellationToken ct)
    {
        if (!Protocol.IsDigest(sha256))
            throw new ArgumentException("Expected SHA-256.", nameof(sha256));
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var http = _http ?? throw new InvalidOperationException("Pair with a controller first.");
        using var request = new HttpRequestMessage(HttpMethod.Get, Protocol.Files + sha256);
        if (offset > 0)
            request.Headers.Range = new RangeHeaderValue(offset, null);
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        try
        {
            response.EnsureSuccessStatusCode();
            var headers = response.Content.Headers;
            if (offset == 0 ? response.StatusCode != HttpStatusCode.OK :
                response.StatusCode != HttpStatusCode.PartialContent ||
                headers.ContentRange is not { Unit: "bytes", From: long from, To: long to, Length: long length }
                || from != offset || to != length - 1 || headers.ContentLength != length - offset)
                throw new InvalidDataException("Controller returned an unexpected file range.");
            var stream = await response.Content.ReadAsStreamAsync(ct);
            return new DownloadStream(response, stream);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private sealed class DownloadStream(HttpResponseMessage response, Stream source) : Stream
    {
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => source.Read(buffer, offset, count);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            source.ReadAsync(buffer, offset, count, ct);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            source.ReadAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing)
                response.Dispose();
            base.Dispose(disposing);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_hub is not null)
            await _hub.DisposeAsync();
        _http?.Dispose();
        _connect.Dispose();
    }
}
