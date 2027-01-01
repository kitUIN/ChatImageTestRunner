using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Runner.Core;

// Only the proof tree crosses the network. Never unpack an instance, a world or a JVM.
public static class ProofBundle
{
    public const long MaxBytes = 512L * 1024 * 1024;
    private const int MaxFiles = 8192;
    private const string Manifest = "file-list.json";
    private sealed record FileList(Assignment Task, int ExitCode, SortedDictionary<string, Artifact> Files);

    public static string Package(string dir) => Path.Combine(dir, "proof.zip");
    public static bool Valid(Artifact file) => Protocol.IsSha(file.Sha256) && file.Size is > 0 and <= MaxBytes;

    private static string Safe(string relative)
    {
        if (relative.Length is 0 or > 240 || relative.Split('/').Any(part => part.Length is 0 or > 128 ||
            part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
            part.IndexOfAny(['\\', ':', '<', '>', '"', '|', '?', '*']) >= 0 || part.Any(char.IsControl) ||
            Regex.IsMatch(part, @"^(?:CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\.|$)", RegexOptions.IgnoreCase)))
            throw new InvalidDataException("非法证据路径");
        if (Path.GetExtension(relative).ToLowerInvariant() is not (".json" or ".jsonl" or ".csv" or ".png" or ".log"
            or ".txt" or ".gif" or ".bin" or ".jpg" or ".webp" or ".jpeg" or ".dat" or ".sha256"))
            throw new InvalidDataException($"不接受这种证据格式 {Path.GetExtension(relative)}");
        return relative;
    }

    private static IEnumerable<FileInfo> Walk(DirectoryInfo dir)
    {
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("证据目录不能是链接");
        foreach (var child in dir.EnumerateFileSystemInfos())
        {
            if (child.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new InvalidDataException("证据不能指向链接");
            if (child is DirectoryInfo sub)
            {
                foreach (var f in Walk(sub)) yield return f;
            }
            else yield return (FileInfo)child;
        }
    }

    public static Artifact Describe(string path)
    {
        using var stream = File.OpenRead(path);
        return new(Convert.ToHexStringLower(SHA256.HashData(stream)), stream.Length);
    }

    public static Artifact Pack(string dir, Assignment task, int exit, CancellationToken ct)
    {
        string root = Path.Combine(dir, "proof");
        var index = new SortedDictionary<string, Artifact>(StringComparer.Ordinal);
        long size = 0;
        using (var zip = ZipFile.Open(Package(dir), ZipArchiveMode.Create))
        {
            foreach (var file in Walk(new(root)))
            {
                ct.ThrowIfCancellationRequested();
                var name = Safe(Path.GetRelativePath(root, file.FullName).Replace('\\','/'));
                if ((size += file.Length) > MaxBytes || index.Count >= MaxFiles || name == Manifest)
                    throw new InvalidDataException("会话证据超过上限或路径冲突");
                index.Add(name, Describe(file.FullName));
                zip.CreateEntryFromFile(file.FullName, name, CompressionLevel.NoCompression);
            }
            using var output = new StreamWriter(zip.CreateEntry(Manifest).Open(), new UTF8Encoding(false));
            output.Write(Protocol.Encode(new FileList(task, exit, index)));
        }
        var fileInfo = Describe(Package(dir));
        if (!Valid(fileInfo) || index.Count == 0) throw new InvalidDataException("证据包为空或过大");
        return fileInfo;
    }

    public static void Extract(string source, string dir, BootResult result)
    {
        if (result.Bundle is not { } expected || !Valid(expected) || Describe(source) != expected)
            throw new InvalidDataException("证据包摘要不匹配");
        using var zip = ZipFile.OpenRead(source);
        if (zip.Entries.Count is < 2 or > MaxFiles + 1 || zip.GetEntry(Manifest) is not { } manifest ||
            manifest.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("缺少有效的证据清单");
        using var reader = new StreamReader(manifest.Open());
        var index = Protocol.Decode<FileList>(reader.ReadToEnd());
        if (index.Task != result.Task || index.ExitCode != result.ExitCode || index.Files.Count != zip.Entries.Count - 1)
            throw new InvalidDataException("混用了不同会话的证据");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        string root = Path.Combine(dir, "proof");
        Directory.CreateDirectory(dir);
        string stage = Directory.CreateDirectory(Path.Combine(dir, "incoming-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            foreach (var entry in zip.Entries)
            {
                if (!names.Add(Safe(entry.FullName))) throw new InvalidDataException("重复的证据路径");
                if (entry == manifest) continue;
                if (!index.Files.TryGetValue(entry.FullName, out var descriptor) || descriptor.Size != entry.Length ||
                    (total += entry.Length) > MaxBytes || entry.CompressedLength != entry.Length)
                    throw new InvalidDataException("证据文件大小或清单不匹配");
                var path = Path.Combine(stage, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using (var output = new FileStream(path, FileMode.CreateNew))
                using (var input = entry.Open())
                {
                    byte[] buffer = new byte[32768];
                    int count;
                    while ((count = input.Read(buffer)) != 0)
                    {
                        if (output.Position + count > entry.Length) throw new InvalidDataException("证据超过声明大小");
                        output.Write(buffer, 0, count);
                    }
                }
                if (Describe(path) != descriptor) throw new InvalidDataException("证据文件摘要错误");
            }
            if (!Directory.Exists(root)) Directory.Move(stage, root);
            else VerifyTree(root, index);
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, true); }
    }

    private static void VerifyTree(string root, FileList index)
    {
        int count = 0;
        foreach (var file in Walk(new(root)))
        {
            var name = Path.GetRelativePath(root, file.FullName).Replace('\\','/');
            if (!index.Files.TryGetValue(name, out var expected) || Describe(file.FullName) != expected)
                throw new InvalidDataException("保存的证据已变化");
            count++;
        }
        if (count != index.Files.Count) throw new InvalidDataException("保存的证据不全");
    }
}
