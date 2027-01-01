using System.Security.Cryptography;
using Runner.Core;
using Runner.Network;
using Runner.Services.Compatibility;

namespace Runner.Services;

// A paired matrix agent accepts only assignments signed by its existing publisher.
// Each poll is bound to a fresh challenge and each offer to the complete assignment.
internal sealed class BaselinePublisher(string node, string keyDirectory)
{
    internal const string Action = "forge-baseline/1";

    internal static string Context(string device, string nonce) =>
        Protocol.Digest(new { protocol = Action, device, nonce });

    internal static CatalogApproval Sign(ECDsa key, Assignment task, string nonce) =>
        CatalogTrust.Sign(key, new(1, Protocol.Digest(task), Context(task.Node, nonce), 1, null));

    internal static void Check(CatalogApproval approval, string pin, Assignment task, string nonce)
    {
        var grant = CatalogTrust.Validate(approval, pin, Protocol.Digest(task), Context(task.Node, nonce));
        if (grant.Update != null || grant.Generation != 1)
            throw new InvalidDataException("基础回归签名范围无效");
    }

    private ECDsa OpenKey()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var key = CngKey.Open(CatalogTrust.KeyName(keyDirectory));
        return new ECDsaCng(key);
    }

    internal string Pin()
    {
        using var key = OpenKey();
        return Protocol.Hash(key.ExportSubjectPublicKeyInfo());
    }

    internal bool Matches(string id) => id == node;

    internal Reply Poll(string id, Request request, Func<Reply> offer)
    {
        if (!Matches(id) || !Guid.TryParseExact(request.Step, "N", out _)) return new("wait");
        var reply = offer();
        if (reply is not { Action: "offer", Task: { } task }) return reply;
        using var key = OpenKey();
        return reply with { Reason = Protocol.Encode(Sign(key, task, request.Step!)) };
    }
}

public sealed partial class RunnerHost
{
    private BaselinePublisher? publisher;
    private string? publisherPin;
    public async Task StartBaselineListenerAsync(string url, string node, string publisherDirectory, bool workConserving)
    {
        if (server != null || matrix != null || discovery != null || inventory != null)
            throw new InvalidOperationException("基础回归需要独立的主节点");
        if (workConserving && !LocalEnabled)
            throw new InvalidOperationException("动态调度需要启用本机执行");
        queue.Prefer(node, workConserving);
        publisher = new(node, publisherDirectory);
        publisherPin = publisher.Pin();
        await ListenAsync(url);
        if (!Devices.Any(d => d.Id == node)) throw new InvalidDataException("指定的主执行节点没有配对");
    }

    public async Task<Capacity> ListenForBaselineAsync(string url, string node, string publisherDirectory,
        TimeSpan timeout, CancellationToken ct)
    {
        await StartBaselineListenerAsync(url, node, publisherDirectory, workConserving: false);
        try { return await queue.PreferredReady.WaitAsync(timeout, ct); }
        catch (TimeoutException) { throw new TimeoutException("首选执行节点未就绪，请检查配对、版本和发布者信任"); }
    }
}
