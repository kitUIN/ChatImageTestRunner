using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Runner.Core;
using SkiaSharp;

namespace Runner.Services.Compatibility;

// Archives contain evidence only. Never extract submitted paths to the controller filesystem.
internal static class MatrixArchive
{
    internal static string PathFor(string dataDir, MatrixLease lease) =>
        Path.Combine(Path.GetFullPath(dataDir), "matrix-proof", lease.Challenge + ".zip");

    // The upload protocol already binds a 32-hex job and a 24-character run to one device.
    internal static string Run(MatrixLease lease) => "20000101-000000-" + lease.Batch[..8];

    internal static string Stage(string root, MatrixItem item, bool passed)
    {
        if (passed) return "GAME_PASSED";
        if (File.Exists(Path.Combine(root, "launch.json"))) return "LAUNCH_VERIFIED";
        if (File.Exists(Path.Combine(root, "prepared.json"))) return "PREPARED";
        return File.Exists(Path.Combine(root, "files.json")) ? "FILES_VERIFIED" : "PENDING";
    }

    internal static string Diagnosis(string root, Exception error)
    {
        var detail = new List<string>();
        for (Exception? e = error; e != null; e = e.InnerException)
            detail.Add(e.GetType().Name + ": " + e.Message);
        if (Directory.Exists(root))
        {
            var files = new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions {
                RecurseSubdirectories = true, MaxRecursionDepth = 4, AttributesToSkip = FileAttributes.ReparsePoint })
                .Where(f => f.Name is "stderr.log" or "error.txt" or "client-A.log" or "client-B.log" or "server.log")
                .OrderByDescending(f => f.Name == "stderr.log").ThenByDescending(f => f.LastWriteTimeUtc).Take(8);
            foreach (var file in files)
            {
                using var input = file.OpenRead();
                input.Seek(Math.Max(0, input.Length - 65536), SeekOrigin.Begin);
                using var reader = new StreamReader(input);
                var lines = reader.ReadToEnd().Split('\n').Where(s => s.Length > 0 &&
                    (file.Name is "stderr.log" or "error.txt" || Regex.IsMatch(s, "Exception|Caused by|Error|FATAL|missing", RegexOptions.IgnoreCase)))
                    .TakeLast(16).Select(s => s[..Math.Min(s.Length, 400)]);
                detail.Add(file.Name + "\n" + string.Join('\n', lines));
            }
        }
        string text = string.Join('\n', detail).Replace(root, "<instance>", StringComparison.OrdinalIgnoreCase);
        text = Regex.Replace(text, @"(?i)(?:[a-z]:[\\/](?:users|documents and settings)[\\/])[^\\/\s]+", "<user>");
        text = Regex.Replace(text, @"(?i)(token|authorization|password|bearer)[\s:=]+[^\s,]+", "$1 <redacted>");
        return text[..Math.Min(text.Length, 16384)];
    }

    internal static Artifact Pack(string dataDir, MatrixLease lease, string root, string? diagnostic)
    {
        var dest = PathFor(dataDir, lease);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        using (var zip = ZipFile.Open(dest + ".tmp", ZipArchiveMode.Create))
        {
            if (diagnostic != null)
            {
                using var writer = new StreamWriter(zip.CreateEntry("diagnostic.txt").Open());
                writer.Write(diagnostic);
            }
            if (Directory.Exists(root))
            {
                void Add(DirectoryInfo dir)
                {
                    foreach (var f in dir.EnumerateFileSystemInfos())
                    {
                        if (f.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("证据包含链接");
                        string name = Path.GetRelativePath(root, f.FullName).Replace('\\', '/');
                        if (f is DirectoryInfo child)
                        {
                            if (f.Name is "env" or "tmp" or "driver" or "server" or "signals" or "client-runs" or "local-game") continue;
                            if (name.Count(c => c == '/') < 7) Add(child);
                        }
                        else if (f.Extension is ".json" or ".jsonl" or ".png" or ".csv" or ".log" or ".bin" &&
                            f.Name != "request.json" && ((FileInfo)f).Length < 67108864)
                            zip.CreateEntryFromFile(f.FullName, name, CompressionLevel.Fastest);
                    }
                }
                Add(new DirectoryInfo(root));
            }
        }
        File.Move(dest + ".tmp", dest);
        return new(CompatPlan.Digest(dest), new FileInfo(dest).Length);
    }

    internal static void Verify(string dir, MatrixLease lease, Artifact archive, byte[]? receipt)
    {
        var file = PathFor(dir, lease);
        if (!Protocol.IsSha(archive.Sha256) || archive.Size is <= 0 or > 536870912 ||
            new FileInfo(file).Length != archive.Size || CompatPlan.Digest(file) != archive.Sha256)
            throw new InvalidDataException("归档证据长度或 SHA-256 不符");
        using var zip = ZipFile.OpenRead(file);
        if (zip.Entries.Count is 0 or > 30000 || zip.Entries.Sum(e => e.Length) > 1073741824 ||
            zip.Entries.Any(e => e.FullName.Contains('\\') || e.FullName.Contains(':') ||
                e.FullName.Split('/').Any(s => s is "" or "." or "..")))
            throw new InvalidDataException("无效证据包");
        var entries = zip.Entries.ToDictionary(e => e.FullName, StringComparer.OrdinalIgnoreCase);
        byte[] Read(string name, int max = 8 * 1024 * 1024)
        {
            if (!entries.TryGetValue(name, out var entry) || entry.Length <= 0 || entry.Length > max)
                throw new InvalidDataException("缺少或超限的原始证据 " + name);
            using var stream = entry.Open();
            var buffer = new byte[entry.Length];
            stream.ReadExactly(buffer);
            return buffer;
        }
        if (receipt == null) return;
        if (lease.Runtime.BuiltIn)
        {
            if (lease.Id.EndsWith(".K14", StringComparison.Ordinal))
            {
                if (!Read("controls.json").AsSpan().SequenceEqual(receipt))
                    throw new InvalidDataException("三组专服收据与归档不符");
                using var controls = JsonDocument.Parse(receipt);
                var groups = controls.RootElement.GetProperty("groups");
                if (groups.GetArrayLength() != 3 || entries.Keys.Count(n => n.EndsWith("/server-check.json", StringComparison.Ordinal)) != 3)
                    throw new InvalidDataException("三组原始专服收据不完整");
                foreach (var group in groups.EnumerateArray())
                {
                    var path = $"instances/{group.GetProperty("id").GetString()}/server-check.json";
                    using var original = JsonDocument.Parse(Read(path));
                    if (!JsonElement.DeepEquals(group, original.RootElement))
                        throw new InvalidDataException("专服对照组原始收据不符");
                }
                return;
            }
            var name = entries.Keys.Single(n => n.EndsWith("/server-check.json", StringComparison.Ordinal));
            if (!Read(name).AsSpan().SequenceEqual(receipt)) throw new InvalidDataException("专服原始收据不符");
            return;
        }
        if (!Read("receipt.json").AsSpan().SequenceEqual(receipt)) throw new InvalidDataException("原始收据不符");
        using var doc = JsonDocument.Parse(receipt);
        var proofs = doc.RootElement.GetProperty("evidence");
        foreach (var proof in proofs.EnumerateObject())
        {
            var raw = Read(proof.Value.GetProperty("file").GetString()!);
            if (Protocol.Hash(raw) != proof.Value.GetProperty("sha256").GetString())
                throw new InvalidDataException("原始证据摘要不符 " + proof.Name);
            if (proof.Name == "frame")
            {
                using var codec = SKCodec.Create(new MemoryStream(raw));
                if (codec == null || codec.EncodedFormat != SKEncodedImageFormat.Png || codec.FrameCount > 1 ||
                    (long)codec.Info.Width * codec.Info.Height > 4096 * 2160 ||
                    codec.GetPixels(codec.Info, out _) != SKCodecResult.Success)
                    throw new InvalidDataException("实际帧解码失败");
            }
        }
        if (Regex.IsMatch(lease.Id,@"\AV\d\d\.(single|single-minimal|single-view|single-view-no-reload|single-input|single-attachment|single-preview|single-settings|single-life|K01|K05|K08|K10|K11)\.V\d\d\z"))
        {
            var client = Read("client-proof.json");
            if (lease.Id.Contains(".single-", StringComparison.Ordinal))
            {
                using var header = JsonDocument.Parse(client);
                if (!JsonElement.DeepEquals(header.RootElement.GetProperty("binding"), doc.RootElement.GetProperty("binding")))
                    throw new InvalidDataException("最小安装回放索引与收据不符");
            }
            return;
        }
        if (Regex.IsMatch(lease.Id,@"\A[A-Z][A-Z0-9]+\.(network|K18|K13|K17|K03|K04|K02)\.V\d\d(?:\.(mod|plugin))?\z"))
        {
            Read("network-proof.json");
            return;
        }
        if (Regex.IsMatch(lease.Id, @"\AV\d\d\.R0[2-7]\.V\d\d\z"))
        {
            using var head = JsonDocument.Parse(Read("network-proof.json"));
            var runs = head.RootElement.GetProperty("runs");
            if (!JsonElement.DeepEquals(head.RootElement.GetProperty("binding"), doc.RootElement.GetProperty("binding")) ||
                runs.GetArrayLength() != 1 || !Regex.IsMatch(runs[0].GetString()!, @"\A[0-9]{8}-[0-9]{6}-[0-9a-f]{8}\z"))
                throw new InvalidDataException("原生故障会话和租约不符");
            string prefix = "s/" + runs[0].GetString() + "/";
            foreach (var name in new[]{"verified.json","session.json","events/A.jsonl","events/B.jsonl",
                "events/coordinator.jsonl","events/server.jsonl","server.json"})
                Read(prefix + name);
            return; // ReplayManagedAsync rechecks the contents and all the frame sequences.
        }
        if (lease.Id.Contains(".network-full.", StringComparison.Ordinal))
        {
            // Extended native transfers need both the replay index and the raw two-world evidence.
            using var header = JsonDocument.Parse(Read("network-proof.json"));
            foreach (var field in new[] { "binding", "sessions" })
                if (!JsonElement.DeepEquals(header.RootElement.GetProperty(field), doc.RootElement.GetProperty(field)))
                    throw new InvalidDataException("原生联机回放索引与收据不符");
        }
        foreach (var session in doc.RootElement.GetProperty("sessions").EnumerateArray())
        {
            var kind = session.GetProperty("through").GetString();
            var path = proofs.GetProperty("verified-" + kind).GetProperty("file").GetString()!;
            var prefix = path[..(path.LastIndexOf('/') + 1)];
            using var context = JsonDocument.Parse(Read(prefix + "session.json"));
            var info = context.RootElement;
            if (info.GetProperty("matrix_binding").GetProperty("challenge").GetString() != lease.Challenge ||
                info.GetProperty("world").GetString() != session.GetProperty("world").GetString() ||
                info.GetProperty("through").GetString() != kind)
                throw new InvalidDataException("世界或租约不符");
            foreach (var role in "AB") Read(prefix + "events/" + role + ".jsonl");
            int step = 0;
            foreach (var tx in session.GetProperty("transfers").EnumerateArray())
            {
                step++;
                string sender = tx.GetProperty("sender").GetString()!, receiver = tx.GetProperty("receiver").GetString()!;
                if (Protocol.Hash(Read($"{prefix}sources/{sender}/{step}/source.bin")) != tx.GetProperty("source").GetString() ||
                    Protocol.Hash(Read($"{prefix}cache/{receiver}/{step}.bin")) != tx.GetProperty("cache").GetString())
                    throw new InvalidDataException("原始传输字节不符");
                string frames = $"{prefix}frames/{receiver}/{step}/";
                Read(frames + "frames.csv");
                if (entries.Keys.Count(k => k.StartsWith(frames, StringComparison.Ordinal) && k.EndsWith(".png")) <
                    tx.GetProperty("frames").GetInt32()) throw new InvalidDataException("预览帧缺失");
            }
        }
    }
}
