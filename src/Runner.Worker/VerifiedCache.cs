using System.Buffers;
using Runner.Core;
using Runner.Minecraft;

namespace Runner.Worker;

// Only a local catalog can supply a file path. Remote nodes always go through
// the normal authorized stream and content validation before any pooling.
public interface ILocalObjectSource : IWorkSource
{
    string Location(string sha256);
}

public sealed class VerifiedCache(string root, bool shareRuntime = false)
{
    private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();
    private readonly string root = Path.GetFullPath(root);
    private readonly RuntimeFileStore? shared = shareRuntime ? RuntimeFileStore.ForDirectory(root) : null;

    public long Bytes => Directory.Exists(root) ? new DirectoryInfo(root)
        .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint })
        .Sum(file => file.Length) : 0;

    public string Location(string relative) => Resolve(relative).FullName;

    private FileInfo Resolve(string relative)
    {
        var path = root;
        foreach (var part in relative.Split('/'))
        {
            if (part is "" or "." or ".." || part.Contains('\\') || part.Contains(':')
                || part.EndsWith(' ') || part.EndsWith('.') || part.IndexOfAny(InvalidNameChars) != -1)
                throw new InvalidDataException("依赖路径无效");
            RejectLink(path);
            path = Path.Combine(path, part);
        }
        return RejectLink(path);
    }

    private static FileInfo RejectLink(string path)
    {
        // One metadata lookup covers files, directories and dangling links. FileInfo
        // returns -1 for a missing path, which would otherwise match every flag.
        var info = new FileInfo(path);
        var attributes = info.Attributes;
        if (attributes != (FileAttributes)(-1) && attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("缓存路径指向了符号链接");
        return info;
    }

    public bool TryLinkVerifiedObject(string source, string sha256, long size)
    {
        if (shared == null || size < RuntimeFileStore.MinimumSize || !Protocol.IsSha(sha256)) return false;
        var target = Location(sha256);
        Directory.CreateDirectory(root);
        return shared.TryLink(source, target, sha256);
    }

    public Task PopulateAsync(IReadOnlyList<RuntimeFile> files, IWorkSource source,
        Action<string> progress, CancellationToken ct, bool environmentObject = false) =>
        PopulateAndCountMissingAsync(files, source, progress, ct, environmentObject);

    // Count absent paths before repair, including shared pool hits, during the verification pass.
    public async Task<int> PopulateAndCountMissingAsync(IReadOnlyList<RuntimeFile> files, IWorkSource source,
        Action<string> progress, CancellationToken ct, bool environmentObject = false)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            if (!environmentObject) new Artifact(f.Sha256, f.Size).Validate();
            else if (!Protocol.IsSha(f.Sha256) || f.Size is <= 0 or > 1073741824 || f.Path != f.Sha256)
                throw new InvalidDataException("环境资源摘要或大小无效");
            if (!names.Add(f.Path) || !names.Add(f.Path + ".part"))
                throw new InvalidDataException("依赖清单包含冲突路径");
        }
        var groups = files.GroupBy(f => f.Sha256).ToArray();
        var missing = new List<(RuntimeFile[] Files, string? Existing)>();
        int linked = 0, absentCount = 0;
        var options = RuntimeFileIO.CreateParallelOptions(ct);
        await Parallel.ForEachAsync(groups, options,
            (group, token) =>
            {
                if (group.Any(f => f.Size != group.First().Size))
                    throw new InvalidDataException("依赖清单无效");
                List<RuntimeFile> absent = [];
                string? existing = null;
                foreach (var file in group)
                {
                    var local = Resolve(file.Path);
                    if (!local.Exists) Interlocked.Increment(ref absentCount);
                    if (Matches(local, file, token))
                    {
                        existing = local.FullName;
                        continue;
                    }
                    if (environmentObject && shared != null && file.Size >= RuntimeFileStore.MinimumSize &&
                        source is ILocalObjectSource disk &&
                        !local.Exists && !File.Exists(local.FullName + ".part"))
                    {
                        var original = disk.Location(file.Sha256);
                        if (Matches(new FileInfo(original), file, token))
                        {
                            // A verified hit requires no payload allocation. Defer new pool
                            // objects and ordinary copies until after the capacity check.
                            Directory.CreateDirectory(root);
                            if (shared.TryLink(original, local.FullName, file.Sha256, publish: false))
                            {
                                Interlocked.Increment(ref linked);
                                continue;
                            }
                            existing = original;
                        }
                    }
                    absent.Add(file);
                }
                if (absent.Count != 0)
                    lock (missing) missing.Add((absent.ToArray(), existing));
                return ValueTask.CompletedTask;
            });
        long total = missing.Sum(g => g.Files.Sum(f => f.Size));
        var free = new DriveInfo(Path.GetPathRoot(root)!).AvailableFreeSpace;
        if (free < total + 512L * 1024 * 1024)
            throw new IOException("磁盘空间不足，无法准备游戏和证据");
        progress($"需准备 {missing.Count} 个文件，约 {total / 1048576.0:F1} MiB，剩余 {free / 1048576} MiB");
        int done = 0;
        await Parallel.ForEachAsync(missing, options,
            async (group, token) =>
            {
                var file = group.Files[0];
                var dest = group.Existing ?? Location(file.Path);
                if (group.Existing == null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    if (await TransferAsync(source, file, dest, environmentObject, token))
                        Interlocked.Increment(ref linked);
                }
                foreach (var copy in group.Files.Skip(group.Existing == null ? 1 : 0))
                {
                    string path = Location(copy.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    if (TryLinkRuntime(dest, path, copy, environmentObject))
                        Interlocked.Increment(ref linked);
                    else await CopyVerifiedAsync(dest, path, copy, token);
                }
                int count = Interlocked.Increment(ref done);
                if (count % 25 == 0 || count == missing.Count) progress($"校验并安装依赖 {count}/{missing.Count}");
            });
        if (linked != 0) progress($"已通过硬链接共享 {linked} 个运行文件");
        return absentCount;
    }

    private bool TryLinkRuntime(string source, string target, RuntimeFile file, bool environmentObject) =>
        file.Size >= RuntimeFileStore.MinimumSize && (environmentObject || file.Path.StartsWith("runtime/", StringComparison.Ordinal)) &&
        shared?.TryLink(source, target, file.Sha256) == true;

    // Repair by replacing one name, never by writing through an existing hard link.
    private static async Task CopyVerifiedAsync(string source, string target, RuntimeFile file, CancellationToken ct)
    {
        string temp = Path.Combine(Path.GetDirectoryName(target)!, Guid.NewGuid().ToString("N") + ".tmp");
        var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            await using (output)
            await using (var input = File.OpenRead(source)) await input.CopyToAsync(output, ct);
            if (!Matches(new FileInfo(temp), file, ct)) throw new InvalidDataException("依赖副本校验失败");
            File.Move(temp, target, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static bool Matches(FileInfo info, RuntimeFile file, CancellationToken ct)
    {
        if (!info.Exists || info.Length != file.Size) return false;
        using var input = info.OpenRead();
        return input.Length == file.Size && RuntimeFileIO.Hash(input, ct) == file.Sha256;
    }

    private async Task<bool> TransferAsync(IWorkSource source, RuntimeFile file, string dest, bool environmentObject, CancellationToken ct)
    {
        var partial = dest + ".part";
        RejectLink(partial);
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await using (var output = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
                {
                    if (output.Length > file.Size) output.SetLength(0);
                    output.Position = output.Length;
                    if (output.Position < file.Size)
                    {
                        await using var input = await source.OpenAsync(file.Sha256, output.Position, ct);
                        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
                        try
                        {
                            while (output.Position < file.Size)
                            {
                                int read = await input.ReadAsync(buffer, ct);
                                if (read == 0) throw new EndOfStreamException("下载提前结束");
                                if (read > file.Size - output.Position) throw new InvalidDataException("下载超出锁定大小");
                                await output.WriteAsync(buffer.AsMemory(0, read), ct);
                            }
                            if (await input.ReadAsync(buffer.AsMemory(0, 1), ct) != 0)
                                throw new InvalidDataException("下载大小不一致");
                        }
                        finally { ArrayPool<byte>.Shared.Return(buffer); }
                    }
                }
                if (Matches(new FileInfo(partial), file, ct))
                {
                    if (TryLinkRuntime(partial, dest, file, environmentObject))
                    {
                        File.Delete(partial);
                        return true;
                    }
                    File.Move(partial, dest, overwrite: true);
                    return false;
                }
                File.Delete(partial);
            }
            catch (InvalidDataException)
            {
                File.Delete(partial);
                throw;
            }
            catch (Exception e) when (attempt < 2 && e is IOException or HttpRequestException)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt + 1), ct);
            }
        }
        throw new InvalidDataException($"SHA-256 校验失败 {file.Path}");
    }

    public void Clear()
    {
        RejectLink(root);
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
