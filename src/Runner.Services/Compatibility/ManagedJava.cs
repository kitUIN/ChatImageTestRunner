using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using Runner.Core;
using Runner.Minecraft;
using Runner.Worker;

namespace Runner.Services.Compatibility;

// Only the contents of the approved Java tree determine its location. No paths
// supplied by a peer, the game, a plan or the machine's JAVA_HOME are accepted.
internal sealed class ManagedJava : IDisposable
{
    private static readonly Regex Alias = new(@"\A(?:j[1-9][0-9]{0,2}|server-jdk)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private readonly List<FileStream> held = [];
    internal Dictionary<string,string> Homes { get; } = new(StringComparer.Ordinal);
    internal int Longest { get; private set; }

    internal static string LocalRoot()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(local) || local.StartsWith(@"\\") ||
            new DriveInfo(Path.GetPathRoot(local)!).DriveType != DriveType.Fixed)
            throw new IOException("托管 JDK 需要本机用户目录");
        return Path.Combine(local,"ChatImageTestRunner","jdk-v1");
    }

    // PrepareAsync calls this only after checking the manifest and all of its
    // objects. Replay intentionally never constructs or opens a Java tree.
    internal async Task<RuntimeFile[]> StageAsync(RuntimeFile[] list, VerifiedCache objects,
        string pool, string env, CancellationToken ct)
    {
        var rest = new List<RuntimeFile>();
        var groups = new Dictionary<string,List<RuntimeFile>>(StringComparer.Ordinal);
        foreach (var f in list)
        {
            int slash = f.Path.IndexOf('/');
            if (slash < 1 || !Alias.IsMatch(f.Path[..slash]))
            {
                rest.Add(f);
                continue;
            }
            string name = f.Path[..slash];
            if (name != name.ToLowerInvariant()) throw new InvalidDataException("托管 JDK 别名大小写不符");
            if (!groups.TryGetValue(name, out var files)) groups.Add(name,files=[]);
            files.Add(f with { Path = f.Path[(slash+1)..] });
        }
        if (groups.Count == 0) throw new InvalidDataException("托管环境没有 JDK");
        var installed = new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (var (name,group) in groups)
        {
            ct.ThrowIfCancellationRequested();
            var files = group.OrderBy(f=>f.Path,StringComparer.Ordinal).ToArray();
            if (!files.Any(f=>f.Path=="bin/java.exe" && f.Size>0) ||
                !files.Any(f=>f.Path=="release" && f.Size>0))
                throw new InvalidDataException("托管 JDK 不完整");
            var id = Protocol.Digest(files);
            if (!installed.TryGetValue(id,out string? home))
            {
                var parent = pool;
                home = Path.Combine(parent,id);
                int length = 1 + files.Max(f=>f.Path.Length);
                // If an unusually deep user profile cannot fit the complete SHA-256,
                // use the already length-checked isolated workspace, never a prefix.
                if (home.Length + length >= 250)
                {
                    parent = env;
                    home = Path.Combine(parent,name);
                }
                if (home.Length + length >= 250) throw new PathTooLongException("JDK 路径过长");
                Longest = Math.Max(Longest,home.Length + length);
                CheckPath(home);
                if (!Directory.Exists(home))
                    await PublishAsync(parent,home,files,objects,ct);
                CheckPath(home);
                await VerifyAsync(home,files,ct);
                installed.Add(id,home);
            }
            Homes.Add(name,home);
        }
        return rest.ToArray();
    }

    private static void CheckPath(string path)
    {
        for (var d = new DirectoryInfo(path); d != null; d = d.Parent)
        {
            var attrs = d.Attributes;
            if (attrs != (FileAttributes)(-1) && (attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                != FileAttributes.Directory) throw new InvalidDataException("托管 JDK 路径不安全");
        }
    }

    private static async Task PublishAsync(string parent, string home, RuntimeFile[] files, VerifiedCache objects,
        CancellationToken ct)
    {
        Directory.CreateDirectory(parent);
        CheckPath(parent);
        if (new DriveInfo(Path.GetPathRoot(parent)!).AvailableFreeSpace < files.Sum(f=>f.Size) + 1073741824)
            throw new IOException("托管 JDK 磁盘空间不足");
        var stage = new VerifiedCache(parent).Location(Guid.NewGuid().ToString("N")+".tmp");
        Directory.CreateDirectory(stage);
        var temp = new VerifiedCache(stage);
        bool published = false;
        try
        {
            await Parallel.ForEachAsync(files,RuntimeFileIO.CreateParallelOptions(ct),(file,token) =>
            {
                string target = temp.Location(file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (file.Size == 0) File.Open(target,FileMode.CreateNew).Dispose();
                else File.Copy(objects.Location(file.Sha256),target);
                if (new FileInfo(target).Length != file.Size || RuntimeFileIO.Hash(target,token)!=file.Sha256)
                    throw new InvalidDataException("托管 JDK 副本校验失败");
                return ValueTask.CompletedTask;
            });
            ct.ThrowIfCancellationRequested();
            CheckPath(stage);
            try { Directory.Move(stage,home); published=true; }
            catch (IOException) when (Directory.Exists(home)) { } // Check the winner's whole tree below.
        }
        finally
        {
            if (!published)
            {
                CheckPath(stage);
                Directory.Delete(stage,true);
            }
        }
    }

    private async Task VerifyAsync(string home, RuntimeFile[] files, CancellationToken ct)
    {
        var expected = files.ToDictionary(f=>f.Path,StringComparer.Ordinal);
        var dirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in files)
            for (int i=f.Path.IndexOf('/'); i>=0; i=f.Path.IndexOf('/',i+1))
                dirs.Add(f.Path[..i]);
        // Enumerate hidden/system files too, and reject a link before descending.
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new(home));
        while (pending.TryPop(out var dir))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var entry in dir.EnumerateFileSystemInfos())
            {
                var relative = entry.FullName[(home.Length+1)..].Replace('\\','/');
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException("托管 JDK 包含链接");
                if (entry is DirectoryInfo sub && dirs.Remove(relative)) pending.Push(sub);
                else if (entry is not FileInfo || !expected.Remove(relative))
                    throw new InvalidDataException("托管 JDK 有额外文件或目录");
            }
        }
        if (expected.Count + dirs.Count > 0) throw new InvalidDataException("托管 JDK 缺少文件");
        var source = new VerifiedCache(home);
        await Parallel.ForEachAsync(files,RuntimeFileIO.CreateParallelOptions(ct),(f,token) =>
        {
            // FileShare.Read keeps the verified files immutable on Windows throughout
            // the lease, including between a version check and a later server restart.
            var stream = File.OpenRead(source.Location(f.Path));
            lock (held) held.Add(stream);
            if (stream.Length != f.Size || OperatingSystem.IsWindows() &&
                (!GetFileInformationByHandleEx(stream.SafeFileHandle,1,out var info,Marshal.SizeOf<StandardInfo>()) ||
                info.NumberOfLinks != 1) || RuntimeFileIO.Hash(stream,token)!=f.Sha256)
                throw new InvalidDataException("托管 JDK 文件长度、链接或 SHA-256 不符");
            return ValueTask.CompletedTask;
        });
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StandardInfo
    {
        public long AllocationSize, EndOfFile;
        public uint NumberOfLinks;
        public byte DeletePending, Directory;
    }

    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file,int kind,out StandardInfo info,int size);

    public void Dispose()
    {
        foreach (var stream in held) stream.Dispose();
        held.Clear();
    }
}
