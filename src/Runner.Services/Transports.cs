using Runner.Controller;
using Runner.Core;
using Runner.Network;
using Runner.Services.Compatibility;

namespace Runner.Services;

internal sealed class LocalSource(BootQueue queue) : IWorkSource
{
    public async Task UploadAsync(Assignment task, Artifact file, string path, CancellationToken ct)
    {
        string dest = queue.UploadPath("local", task.JobId, task.RunId, file.Sha256, file.Size)
            ?? throw new UnauthorizedAccessException("证据租约已失效");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        await using var source = File.OpenRead(path);
        await using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None);
        await source.CopyToAsync(output, ct);
    }

    public Task<Reply> ExchangeAsync(Request request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request is { Action: "poll", Capacity: { AllowBoot: false, AllowServer: false, AllowNetwork: false } })
            return Task.FromResult(new Reply("wait"));
        return Task.FromResult(queue.Exchange("local", request));
    }

    public Task<Stream> OpenAsync(string sha256, long offset, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string path = queue.FindFile("local", sha256) ?? throw new UnauthorizedAccessException("制品不在当前租约中");
        var stream = File.OpenRead(path);
        stream.Position = offset;
        return Task.FromResult<Stream>(stream);
    }
}

internal sealed class RemoteSource(NodeClient client, string? baselinePublisher = null) : IWorkSource
{
    public Task UploadAsync(Assignment task, Artifact file, string path, CancellationToken ct) =>
        client.UploadAsync(task.JobId, task.RunId, file.Sha256, path, ct);

    public async Task<Reply> ExchangeAsync(Request request, CancellationToken ct)
    {
        bool signedPoll = baselinePublisher != null && request.Action == "poll";
        if (signedPoll) request = request with { Step = Guid.NewGuid().ToString("N") };
        var reply = Protocol.Decode<Reply>(await client.ExchangeAsync(Protocol.Encode(request), ct));
        if (signedPoll && reply is { Action: "offer", Task: { } task })
            BaselinePublisher.Check(Protocol.Decode<CatalogApproval>(reply.Reason ?? ""), baselinePublisher!, task, request.Step!);
        return reply;
    }

    public Task<Stream> OpenAsync(string sha256, long offset, CancellationToken ct) =>
        client.DownloadAsync(sha256, offset, ct);
}

internal sealed class NodeHandler(BootQueue queue, Func<string, MatrixRequest, MatrixReply> matrix,
    Func<MatrixCoordinator?>? current = null, Func<string,string,string?>? inventory = null,
    BaselinePublisher? publisher = null) : INodeHandler
{
    public string? UploadPath(string deviceId, string jobId, string runId, string sha256, long size) =>
        current?.Invoke()?.Upload(deviceId, jobId, runId, sha256, size) ?? queue.UploadPath(deviceId, jobId, runId, sha256, size);

    public Task<string> ExchangeAsync(string deviceId, string message, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (message.StartsWith(MatrixRequest.Prefix, StringComparison.Ordinal))
        {
            var request = Protocol.Decode<MatrixRequest>(message[MatrixRequest.Prefix.Length..]);
            return Task.FromResult(Protocol.Encode(matrix(deviceId, request)));
        }
        var command = Protocol.Decode<Request>(message);
        Reply Exchange() => queue.Exchange(deviceId, command);
        return Task.FromResult(Protocol.Encode(publisher != null && command.Action == "poll"
            ? publisher.Poll(deviceId, command, Exchange) : Exchange()));
    }

    public string? FindFile(string deviceId, string sha256) => current?.Invoke()?.Find(deviceId, sha256) ?? inventory?.Invoke(deviceId,sha256) ?? queue.FindFile(deviceId, sha256);
}
