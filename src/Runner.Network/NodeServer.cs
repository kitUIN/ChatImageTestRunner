using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Runner.Network;

public sealed record TransportSnapshot(int Tcp, int Tls, int Rejected, Dictionary<string,int> Authenticated,
    string[] Connected);

public sealed class NodeServer : IAsyncDisposable
{
    private sealed record Enrollment(PairedDevice Device, string TokenHash);
    private sealed record Identity(byte[] Certificate, Enrollment[] Enrollments);

    private readonly LocalStore _store;
    private readonly EvidenceUpload _uploads;
    private readonly X509Certificate2 _certificate;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, CancellationTokenSource> _active = [];
    private readonly Dictionary<string, int> _authenticated = [];
    private readonly Dictionary<string, int> _connected = [];
    private int tcp, tls, rejected;
    private Identity _identity;
    private string? _code;
    private DateTimeOffset _expires;
    private int _attempts;
    private WebApplication? _app;

    internal INodeHandler Handler { get; }
    public string Address { get; private set; } = "";
    public string Fingerprint => _certificate.GetCertHashString(HashAlgorithmName.SHA256);

    public IReadOnlyList<PairedDevice> Devices
    {
        get { lock (_gate) return _identity.Enrollments.Select(entry => entry.Device).ToArray(); }
    }

    // The pre-authentication counters describe the listener, never a particular paired device.
    public TransportSnapshot Transport
    {
        get { lock (_gate) return new(tcp, tls, rejected, new(_authenticated),
            _connected.Where(p => p.Value > 0).Select(p => p.Key).ToArray()); }
    }

    internal void Contact(string id, bool opened)
    {
        lock (_gate)
        {
            if (opened) _authenticated[id] = _authenticated.GetValueOrDefault(id) + 1;
            _connected[id] = Math.Max(0, _connected.GetValueOrDefault(id) + (opened ? 1 : -1));
        }
    }

    internal bool IsActive(string deviceId)
    {
        lock (_gate) return _active.ContainsKey(deviceId);
    }

    private IPAddress? installPeer;
    private string? installer;
    private string? installRoute;
    public string PublicKeyPin => Convert.ToBase64String(SHA256.HashData(_certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    public void OfferInstaller(IPAddress peer, string path, string sha256)
    {
        if (_app != null || !Protocol.IsDigest(sha256) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("需要明确的安装程序和下载节点");
        installer = path;
        installPeer = peer;
        installRoute = "/v1/install/" + sha256 + "/Runner.Cli.exe";
    }

    public NodeServer(string stateDir, INodeHandler handler, TimeProvider? clock = null, string? identityDir = null)
    {
        Handler = handler;
        _clock = clock ?? TimeProvider.System;
        if (identityDir != null && !File.Exists(Path.Combine(identityDir,"network","controller.bin")))
            throw new InvalidOperationException("指定目录没有主节点身份");
        _store = new LocalStore(identityDir ?? stateDir, "controller");
        _uploads = new EvidenceUpload(this, stateDir);
        _identity = _store.Read<Identity>() ?? CreateIdentity();
        // Windows Schannel needs a key container while Kestrel is using the certificate.
        _certificate = X509CertificateLoader.LoadPkcs12(_identity.Certificate, null,
            OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
        foreach (var entry in _identity.Enrollments)
            _active.Add(entry.Device.Id, new CancellationTokenSource());
    }

    private Identity CreateIdentity()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=ChatImage Controller", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
        {
            new("1.3.6.1.5.5.7.3.1") // TLS server authentication
        }, true));
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        var identity = new Identity(certificate.Export(X509ContentType.Pfx), []);
        _store.Write(identity);
        return identity;
    }

    public async Task StartAsync(string listenUrl, CancellationToken ct)
    {
        if (_app is not null)
            throw new InvalidOperationException("Controller already started.");
        var endpoint = Protocol.Endpoint(listenUrl);
        // Kestrel interprets an unknown hostname as all interfaces. Bind exactly the requested IP.
        var ip = endpoint.Host == "localhost" ? IPAddress.Loopback : IPAddress.Parse(endpoint.DnsSafeHost);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            Args = []
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 2048;
            options.Listen(ip, endpoint.Port, listener =>
            {
                listener.Use(next => connection => { Interlocked.Increment(ref tcp); return next(connection); });
                listener.UseHttps(_certificate);
                listener.Use(next => connection => { Interlocked.Increment(ref tls); return next(connection); });
            });
        });
        builder.Services.AddSingleton(this);
        builder.Services.AddSignalR(options => options.MaximumReceiveMessageSize = Protocol.WireLimit);
        var app = builder.Build();
        if (installRoute != null)
        {
            // Bootstrap has no device token yet. Only this peer, this exact signed-off CLI
            // and this short-lived listener are eligible. Never expose a directory.
            app.Use(async (context,next) =>
            {
                if (context.Request.Path != installRoute) { await next(context); return; }
                if (!HttpMethods.IsGet(context.Request.Method) || context.Connection.RemoteIpAddress?.Equals(installPeer) != true)
                { context.Response.StatusCode = 403; return; }
                await Results.File(installer!,"application/octet-stream").ExecuteAsync(context);
            });
        }
        app.Use(AuthenticateAsync);
        app.MapPost(Protocol.Pair, (PairRequest request) => Pair(request));
        app.MapMethods(EvidenceUpload.Route, [HttpMethods.Head, HttpMethods.Put], _uploads.ReceiveAsync);
        app.MapHub<NodeHub>(Protocol.Control, options =>
        {
            options.Transports = HttpTransportType.WebSockets;
            options.ApplicationMaxBufferSize = Protocol.WireLimit;
            options.TransportMaxBufferSize = Protocol.WireLimit;
        });
        app.MapGet(Protocol.Files + "{sha256}", (HttpContext context, string sha256) =>
        {
            if (!Protocol.IsDigest(sha256))
                return Results.BadRequest();
            var id = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
            var path = Handler.FindFile(id, sha256);
            return path is not null && File.Exists(path)
                ? Results.File(path, "application/octet-stream", enableRangeProcessing: true)
                : Results.NotFound();
        });
        try
        {
            await app.StartAsync(ct);
            Address = app.Urls.Single();
            _app = app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    public string CreatePairingCode()
    {
        lock (_gate)
        {
            _expires = _clock.GetUtcNow().AddMinutes(5);
            _attempts = 8;
            return _code = RandomNumberGenerator.GetInt32(100_000_000, 1_000_000_000).ToString();
        }
    }

    private IResult Pair(PairRequest request)
    {
        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 64 || name.Any(char.IsControl))
            return Results.BadRequest();
        lock (_gate)
        {
            if (_code is null || _clock.GetUtcNow() >= _expires || _attempts <= 0)
                return Results.Unauthorized();
            _attempts--;
            if (_code != request.Code)
                return Results.Unauthorized();
            _code = null;

            var device = new PairedDevice(Guid.NewGuid().ToString("N"), name);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var entry = new Enrollment(device, Protocol.TokenHash(token));
            Save([.. _identity.Enrollments, entry]);
            _active.Add(device.Id, new CancellationTokenSource());
            return Results.Ok(new PairResponse(device.Id, token));
        }
    }

    private void Save(Enrollment[] enrollments)
    {
        var updated = _identity with { Enrollments = enrollments };
        _store.Write(updated);
        _identity = updated;
    }

    public void Revoke(string deviceId)
    {
        CancellationTokenSource revoked;
        lock (_gate)
        {
            if (!_active.TryGetValue(deviceId, out revoked!))
                return;
            Save(_identity.Enrollments.Where(entry => entry.Device.Id != deviceId).ToArray());
            _active.Remove(deviceId);
        }
        // Also abort this device's established WebSocket and outstanding file transfers.
        revoked.Cancel();
        revoked.Dispose();
    }

    private async Task AuthenticateAsync(HttpContext context, RequestDelegate next)
    {
        if (context.Request.Path == Protocol.Pair)
        {
            await next(context);
            return;
        }
        var auth = context.Request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        var hash = auth.StartsWith(prefix, StringComparison.Ordinal) && auth.Length == prefix.Length + 64
            ? Protocol.TokenHash(auth[prefix.Length..]) : null;
        CancellationToken revoked;
        lock (_gate)
        {
            var device = _identity.Enrollments.FirstOrDefault(entry => entry.TokenHash == hash)?.Device;
            if (device is null || !_active.TryGetValue(device.Id, out var source))
            {
                if (context.Request.Path == Protocol.Control) rejected++;
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, device.Id)], "Device"));
            revoked = source.Token;
        }
        using var registration = revoked.Register(context.Abort);
        await next(context);
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource[] active;
        lock (_gate)
        {
            _code = null;
            active = _active.Values.ToArray();
            _active.Clear();
        }
        foreach (var source in active)
        {
            source.Cancel();
            source.Dispose();
        }
        if (_app is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await _app.StopAsync(timeout.Token);
            await _app.DisposeAsync();
            _app = null;
        }
        _certificate.Dispose();
    }
}
