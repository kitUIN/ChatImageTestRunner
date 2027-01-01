namespace Runner.Minecraft;

/// <summary>Share only immutable server inputs, with the per-node cache as fallback.</summary>
internal sealed class ServerJarStore(string dataDir)
{
    private readonly string cache = Path.GetFullPath(Path.Combine(dataDir, "cache"));
    private readonly RuntimeFileStore? shared = RuntimeFileStore.ForDirectory(dataDir);

    internal static bool Shareable(string relative)
    {
        string name = relative.Replace('\\', '/');
        if (!name.EndsWith(".jar", StringComparison.Ordinal) ||
            name.Split('/').Any(part => part is "" or "." or ".." || part.Contains(':'))) return false;
        return name.StartsWith("libraries/", StringComparison.Ordinal) ||
            name.StartsWith("versions/", StringComparison.Ordinal) ||
            name.StartsWith("cache/mojang_", StringComparison.Ordinal) && name.LastIndexOf('/') == 5 ||
            name is "server.jar" or "fabric-server-launch.jar" or "minecraft_server.1.16.5.jar";
    }

    internal void Stage(string source, string target, string relative)
    {
        if (OperatingSystem.IsWindows() && Shareable(relative) &&
            string.Equals(Path.GetPathRoot(cache), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (TryLink(source, target)) return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException
                or System.Security.SecurityException)
            {
                // Cache unavailable, unsupported ACLs, or concurrent eviction. Copy exclusively below.
            }
        }
        File.Copy(source, target);
    }

    // Paper and Leaves extract additional runtime JARs on first boot. Only consolidate
    // these after both launches have exited and their final receipt has passed.
    internal void CompactExtracted(string root)
    {
        if (!OperatingSystem.IsWindows() ||
            !string.Equals(Path.GetPathRoot(cache), Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase)) return;
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var name in new[] { "libraries", "versions" })
        {
            var dir = new DirectoryInfo(Path.Combine(root, name));
            try
            {
                if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    dir.Parent!.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                foreach (var file in dir.EnumerateFiles("*.jar", options))
                {
                    if (!Shareable(Path.GetRelativePath(root, file.FullName))) continue;
                    var link = file.FullName + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    if (!TryLink(file.FullName, link)) continue;
                    try
                    {
                        if (ServerRuntime.Hash(file.FullName) == ServerRuntime.Hash(link))
                            File.Move(link, file.FullName, overwrite: true);
                    }
                    finally { File.Delete(link); }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException
                or System.Security.SecurityException)
            {
                Console.Error.WriteLine($"保留本轮未合并的 {name} 文件：{e.Message}");
            }
        }
    }

    private bool TryLink(string source, string target)
    {
        if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint)) return false;
        var digest = ServerRuntime.Hash(source);
        return shared?.TryLink(source, target, digest) == true ||
            new RuntimeFileStore(Path.Combine(cache, "server-jars-v1")).TryLink(source, target, digest);
    }
}
