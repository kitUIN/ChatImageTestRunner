using System.Buffers;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Runner.Network;

// HEAD returns the durable offset. Each PUT contains one contiguous Content-Range.
// A reported offset equal to size means the controller has verified and published the file.
internal sealed class EvidenceUpload(NodeServer server, string stateDir)
{
    private const string Prefix = "/v1/evidence/";
    public const string Route = Prefix + "{jobId}/{runId}/{sha256}/{size:long}";
    private const string OffsetHeader = "Upload-Offset";
    private const int ChunkSize = 1024 * 1024;
    private const long MaxSize = 512L * ChunkSize;
    private readonly string _bindings = Path.GetFullPath(Path.Combine(stateDir, "network", "uploads"));

    // A bounded set of locks limits in-flight buffers without growing a lock table per remote job.
    private readonly SemaphoreSlim[] _writers = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private static bool Valid(string job, string run, string digest) =>
        job is { Length: 32 } && job.All(char.IsAsciiHexDigitLower) &&
        run is { Length: 24 } && Regex.IsMatch(run, @"\A[0-9]{8}-[0-9]{6}-[0-9a-f]{8}\z") &&
        Protocol.IsDigest(digest);

    public async Task<IResult> ReceiveAsync(HttpContext context, string jobId, string runId, string sha256, long size)
    {
        // The controller otherwise caps request bodies at 2 KiB. Apply the upload cap before
        // returning any range errors so Kestrel can drain the rejected segment on keep-alive.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = ChunkSize;
        if (!Valid(jobId, runId, sha256) || size <= 0)
            return Results.BadRequest();
        if (size > MaxSize)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        var request = context.Request;
        var head = HttpMethods.IsHead(request.Method);
        long start = 0;
        if (!head)
        {
            if (request.ContentLength is not (> 0 and <= ChunkSize)
                || !ContentRangeHeaderValue.TryParse(request.Headers.ContentRange, out var range)
                || range is not { Unit: "bytes", From: long from, To: long to, Length: long total }
                || total != size || to >= size || to - from + 1 != request.ContentLength)
                return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            start = from;
        }

        var device = context.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
        var ct = context.RequestAborted;
        var gate = _writers[(uint)HashCode.Combine(jobId, runId) % _writers.Length];
        sha256 = sha256.ToLowerInvariant();
        string? Destination() => server.IsActive(device)
            ? server.Handler.UploadPath(device, jobId, runId, sha256, size) : null;

        IResult Offset(long value, bool stale = false)
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers[OffsetHeader] = value.ToString(CultureInfo.InvariantCulture);
            return stale ? Results.Conflict() : Results.NoContent();
        }

        await gate.WaitAsync(ct);
        try
        {
            var path = Destination();
            if (path is null || !Path.IsPathFullyQualified(path))
                return Results.NotFound();
            var part = path + ".part";
            var binding = Path.Combine(_bindings, jobId + "-" + runId);
            var identity = FormattableString.Invariant($"{device} {sha256} {size}");
            if (File.Exists(binding) && File.ReadAllText(binding) != identity)
                return Results.Conflict();
            if (File.Exists(path))
                return await MatchesAsync(path, sha256, size, ct) ? Offset(size) : Results.UnprocessableEntity();

            long offset = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (offset > size)
                return Results.Conflict();
            if (offset < size)
            {
                if (head) return Offset(offset);
                if (start != offset)
                    return Offset(offset, stale: true);
                var count = (int)request.ContentLength!.Value;
                var buffer = ArrayPool<byte>.Shared.Rent(count);
                try
                {
                    // Don't append a truncated HTTP request, or data from a lease revoked during the read.
                    await request.Body.ReadExactlyAsync(buffer.AsMemory(0, count), ct);
                    if (Destination() != path) return Results.NotFound();
                    if (!File.Exists(binding))
                    {
                        Directory.CreateDirectory(_bindings);
                        File.WriteAllText(binding + ".tmp", identity);
                        File.Move(binding + ".tmp", binding);
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await using var file = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.None,
                        4096, FileOptions.Asynchronous);
                    await file.WriteAsync(buffer.AsMemory(0, count), ct);
                    offset += count;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
                if (offset < size) return Offset(offset);
            }

            // A prior connection may have dropped after writing the last chunk but before hashing it.
            if (!await MatchesAsync(part, sha256, size, ct))
            {
                File.Delete(part);
                File.Delete(binding);
                return Results.UnprocessableEntity();
            }
            if (Destination() != path) return Results.NotFound();
            ct.ThrowIfCancellationRequested();
            File.Move(part, path);
            return Offset(size);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<bool> MatchesAsync(string file, string digest, long size, CancellationToken ct)
    {
        await using var stream = File.OpenRead(file);
        return stream.Length == size && Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct)) == digest;
    }

    public static async Task SendAsync(HttpClient http, string jobId, string runId, string sha256, string path,
        CancellationToken ct)
    {
        if (!Valid(jobId, runId, sha256))
            throw new ArgumentException("Invalid evidence job, run or SHA-256.");
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var size = source.Length;
        if (size is <= 0 or > MaxSize)
            throw new InvalidDataException("Evidence must be between 1 byte and 512 MiB.");
        sha256 = sha256.ToLowerInvariant();
        if (Convert.ToHexStringLower(await SHA256.HashDataAsync(source, ct)) != sha256)
            throw new InvalidDataException("Evidence SHA-256 mismatch.");
        var uri = FormattableString.Invariant($"{Prefix}{jobId}/{runId}/{sha256}/{size}");
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkSize);
        try
        {
            for (var retry = 0; ; retry++)
            {
                try
                {
                    using var probe = new HttpRequestMessage(HttpMethod.Head, uri);
                    var offset = await SendChunkAsync(http, probe, size, ct);
                    while (offset < size)
                    {
                        source.Position = offset;
                        int count = (int)Math.Min(ChunkSize, size - offset);
                        await source.ReadExactlyAsync(buffer.AsMemory(0, count), ct);
                        using var request = new HttpRequestMessage(HttpMethod.Put, uri);
                        request.Content = new ByteArrayContent(buffer, 0, count);
                        request.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + count - 1, size);
                        var next = await SendChunkAsync(http, request, size, ct);
                        if (next <= offset)
                            throw new InvalidDataException("The controller did not advance the upload offset.");
                        offset = next;
                    }
                    return;
                }
                catch (Exception ex) when (retry < 4 && !ct.IsCancellationRequested && Transient(ex))
                {
                    // Never guess whether the previous chunk arrived. Re-probe after a lost response.
                    await Task.Delay(250 << retry, ct);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static bool Transient(Exception ex) => ex is TaskCanceledException or
        HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
            or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout
            or HttpStatusCode.UnprocessableEntity };

    private static async Task<long> SendChunkAsync(HttpClient http, HttpRequestMessage request, long size,
        CancellationToken ct)
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.Conflict || !response.Headers.Contains(OffsetHeader))
            response.EnsureSuccessStatusCode();
        if (!response.Headers.TryGetValues(OffsetHeader, out var values)
            || !long.TryParse(values.SingleOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var offset)
            || offset < 0 || offset > size)
            throw new InvalidDataException("Invalid evidence offset.");
        return offset;
    }
}
