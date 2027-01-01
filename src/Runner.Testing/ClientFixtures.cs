using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SkiaSharp;
using static Runner.Testing.ClientProof;

namespace Runner.Testing;

public sealed class ClientFixtures : IAsyncDisposable
{
    private readonly WebApplication? server;
    public string Url { get; }

    private ClientFixtures(WebApplication? server = null, string url = "") => (this.server, Url) = (server, url);

    public ValueTask DisposeAsync() => server?.DisposeAsync() ?? ValueTask.CompletedTask;

    internal static async Task<ClientFixtures> CreateAsync(string dir, string run, string driver, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CheckDirectory(dir);
        string tag = run[^8..];
        bool history = driver == "history";
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        void Save(string file, byte[] content)
        {
            using var output = new FileStream(Path.Combine(dir, file), FileMode.CreateNew, FileAccess.Write);
            output.Write(content);
        }

        bool visual = ClientCases.IsVisual(driver);
        if (visual)
        {
            Save("requests.txt", Encoding.ASCII.GetBytes(run + "\n"));
            for (int i = 1; i <= 4; i++)
                files.Add($"/{tag}-{(char)('a' + i - 1)}.png", MediaFrames.Generate(tag, "A", driver, i, "chart.png"));
            files.Add($"/{tag}-broken.png", "not an image"u8.ToArray());
        }
        else if (history || driver == "attachment")
        {
            Save("config.json", JsonSerializer.SerializeToUtf8Bytes(Config(run, driver)));
            if (!history)
            {
                byte[] input = CacheImage(tag, attachment: true);
                Require(input.Length > 30000, "附件未达到多片传输大小");
                Save($"input {tag}, upload.png", input);
                Save("source.sha256", Encoding.ASCII.GetBytes(MediaFrames.Digest(input)));
                return new();
            }
            Save("requests.json", "[]"u8.ToArray());
            foreach (string name in new[] { "A", "B" })
            {
                var image = CacheImage(tag, reverse: name == "B");
                Save($"source-{name}.png", image);
                files.Add($"/{tag}-{name}.png", image);
            }
        }
        else if (ClientCases.HasMedia(driver))
        {
            var manifest = new Dictionary<string, object>();
            foreach (string asset in MediaFrames.Assets)
            {
                int count = MediaFrames.Count(asset);
                string file = $"{tag}-{asset}";
                byte[] content = MediaFrames.Generate(tag, "A", driver, 1, asset);
                Save(file, content);
                files.Add("/" + file, content);
                manifest.Add(asset, new
                {
                    file, size = content.Length, sha256 = MediaFrames.Digest(content),
                    width = count == 1 ? 240 : 128, height = count == 1 ? 120 : 96, frames = count,
                    marker = MediaFrames.Marker(tag, "A", driver, 1, asset),
                    durations_ms = Enumerable.Repeat(count == 1 ? 0 : 300, count)
                });
            }
            Save("fixtures.json", JsonSerializer.SerializeToUtf8Bytes(new
            {
                generator = MediaFrames.Generator, seed = tag, role = "A", case_id = driver, message = 1, files = manifest
            }));
        }
        else return new();

        var requests = new List<string>();
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.MaxConcurrentConnections = 16;
        });
        var app = builder.Build();
        app.Run(async context =>
        {
            var request = context.Request;
            var response = context.Response;
            string path = request.Path.Value ?? "";
            bool head = HttpMethods.IsHead(request.Method);
            if (!HttpMethods.IsGet(request.Method) && !(head && !history))
            {
                response.StatusCode = 405;
                return;
            }

            byte[]? body;
            if (history)
            {
                // Consume each image once. A reload must come from the client's disk cache.
                lock (requests)
                {
                    if (request.QueryString.HasValue) path = "";
                    files.Remove(path, out body);
                    if (requests.Count < 64)
                    {
                        requests.Add(body is null ? "repeated-or-unexpected" : path[^5].ToString());
                        File.WriteAllBytes(Path.Combine(dir, "requests.json"), JsonSerializer.SerializeToUtf8Bytes(requests));
                    }
                }
            }
            else files.TryGetValue(path, out body);
            if (visual)
            {
                lock (requests)
                {
                    string target = path + request.QueryString.Value;
                    if (requests.Count >= 64 || target.Length > 96 || !target.StartsWith("/" + tag + "-", StringComparison.Ordinal)
                        || target.Any(ch => !char.IsAsciiLetterOrDigit(ch) && !"/-.?=&".Contains(ch)))
                        target = "unexpected";
                    if (requests.Count <= 64)
                    {
                        requests.Add(target);
                        File.AppendAllText(Path.Combine(dir, "requests.txt"),
                            $"{request.Method} {target} {(body == null ? 404 : 200)}\n");
                    }
                }
            }
            if (body is null)
            {
                response.StatusCode = history ? 410 : 404;
                return;
            }
            response.ContentType = path.EndsWith(".gif", StringComparison.Ordinal) ? "image/gif" : "image/png";
            response.ContentLength = body.Length;
            response.Headers.CacheControl = "no-store";
            if (!head) await response.Body.WriteAsync(body, context.RequestAborted);
        });

        try
        {
            await app.StartAsync(ct);
            return new(app, $"{app.Urls.Single()}/{tag}-");
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    internal static Dictionary<string, object> Config(string run, string driver)
    {
        var config = new Dictionary<string, object>
        {
            ["limitWidth"] = 120, ["limitHeight"] = 60, ["cachePath"] = $"{driver}-cache-{run}",
            ["diskCacheEnabled"] = true, ["maxMemoryMB"] = 0, ["maxDiskCacheMB"] = 8
        };
        if (driver == "history") config.Add("maxTextureMemoryMB", 0);
        return config;
    }

    private static byte[] CacheImage(string tag, bool attachment = false, bool reverse = false)
    {
        int width = attachment ? 240 : 120, height = width / 2;
        using var bitmap = new SKBitmap(width, height);
        var pixels = new SKColor[width * height];
        var random = new Random(unchecked((int)Convert.ToUInt32(tag, 16)));
        for (int i = 0; i < pixels.Length; i++)
        {
            int x = i % width, y = i / width;
            int quadrant = x * 2 / width + 2 * (y * 2 / height);
            pixels[i] = attachment && (Math.Abs(x % 120 - 60) > 27 || Math.Abs(y % 60 - 30) > 17)
                ? new SKColor((uint)random.Next(1 << 24) | 0xff000000)
                : MediaFrames.Colors[reverse ? 3 - quadrant : quadrant];
        }
        bitmap.Pixels = pixels;
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }
}
