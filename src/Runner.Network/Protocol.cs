using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.SignalR;

namespace Runner.Network;

public record PairedDevice(string Id, string Name);

public interface INodeHandler
{
    Task<string> ExchangeAsync(string deviceId, string message, CancellationToken ct);
    string? FindFile(string deviceId, string sha256);
    string? UploadPath(string deviceId, string jobId, string runId, string sha256, long size) => null;
}

internal record PairRequest(string Code, string Name);
internal record PairResponse(string Id, string Token);

internal static class Protocol
{
    public const string Pair = "/v1/pair";
    public const string Control = "/v1/control";
    public const string Files = "/v1/files/";
    public const int WireLimit = 5 * 1024 * 1024; // Allow for the SignalR envelope and JSON escaping.

    public static Uri Endpoint(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || uri.UserInfo.Length > 0 || uri.PathAndQuery != "/" || uri.Fragment.Length > 0)
            throw new ArgumentException("Expected a controller address such as https://192.168.1.10:8443.");
        return uri;
    }

    public static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    public static void CheckSize(string message)
    {
        if (message is null || Encoding.UTF8.GetByteCount(message) > 4 * 1024 * 1024)
            throw new InvalidDataException("Expected a message no larger than 4 MiB.");
    }

    public static string TokenHash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

internal sealed class NodeHub(NodeServer server) : Hub
{
    public override Task OnConnectedAsync()
    {
        if (Context.UserIdentifier is { } id) server.Contact(id, true);
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.UserIdentifier is { } id) server.Contact(id, false);
        return base.OnDisconnectedAsync(exception);
    }

    public async Task<string> Exchange(string message)
    {
        Protocol.CheckSize(message);
        // A message may already be queued on a WebSocket when a device is revoked.
        if (Context.UserIdentifier is not { } id || !server.IsActive(id))
            throw new HubException("Device is not paired.");
        var reply = await server.Handler.ExchangeAsync(id, message, Context.ConnectionAborted);
        Protocol.CheckSize(reply);
        return reply;
    }
}
