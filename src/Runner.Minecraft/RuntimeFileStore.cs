using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Runner.Minecraft;

/// <summary>Optional same-volume sharing of verified, immutable runtime bytes.</summary>
public sealed class RuntimeFileStore
{
    public const long MinimumSize = 64 * 1024;
    [SupportedOSPlatform("windows")]
    private static FileSystemRights Writes => FileSystemRights.WriteData | FileSystemRights.AppendData;
    private readonly string directory;
    private readonly SecurityIdentifier? user;

    internal RuntimeFileStore(string directory, SecurityIdentifier? user = null)
    {
        this.directory = directory;
        this.user = user;
    }

    // A checkout's .local tree is the boundary shared by its nested batch directories.
    // Never guess a common parent of arbitrary --data-dir paths or use a remote setting.
    public static RuntimeFileStore? ForDirectory(string path) =>
        Resolve(path, Environment.GetEnvironmentVariable("CHATIMAGE_RUNNER_SHARED_CACHE"));

    internal static RuntimeFileStore? Resolve(string path, string? setting)
    {
        if (!OperatingSystem.IsWindows() || string.Equals(setting, "off", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var target = new DirectoryInfo(path);
            if (string.IsNullOrWhiteSpace(setting))
            {
                for (var p = target; p != null; p = p.Parent)
                    if (p.Name.Equals(".local", StringComparison.OrdinalIgnoreCase))
                    {
                        setting = p.FullName;
                        break;
                    }
            }
            if (string.IsNullOrWhiteSpace(setting) || !Path.IsPathFullyQualified(setting)) return null;
            var root = new DirectoryInfo(setting);
            if (root.FullName.StartsWith(@"\\") ||
                !root.Root.FullName.Equals(target.Root.FullName, StringComparison.OrdinalIgnoreCase)) return null;
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } sid) return null;
            return new RuntimeFileStore(Path.Combine(root.FullName, "shared-runtime-v1", sid.Value), sid);
        }
        catch (Exception e) when (Unavailable(e)) { return null; }
    }

    private static bool Unavailable(Exception e) => e is IOException or UnauthorizedAccessException
        or NotSupportedException or ArgumentException or System.Security.SecurityException;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr securityAttributes);

    // The caller has already verified the source. Only create a new name, never open
    // an existing target for writing. Cache failures leave the ordinary copy path intact.
    public bool TryLink(string source, string target, string digest, bool publish = true)
    {
        if (!OperatingSystem.IsWindows() || digest.Length != 64 || !digest.All(char.IsAsciiHexDigitLower))
            return false;
        try
        {
            if (!string.Equals(Path.GetPathRoot(directory), Path.GetPathRoot(target), StringComparison.OrdinalIgnoreCase)
                || Path.Exists(target)
                || File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint)) return false;
            for (var p = new DirectoryInfo(directory); p != null; p = p.Parent)
                if (p.Exists && p.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            var obj = new FileInfo(Path.Combine(directory, digest));
            if (!obj.Exists)
            {
                if (!publish || Directory.CreateDirectory(directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return false;
                Publish(source, obj, digest);
            }
            obj.Refresh();
            if (!obj.Exists || obj.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
            using var held = File.OpenRead(obj.FullName);
            return Protected(held) && RuntimeFileIO.Hash(held) == digest &&
                CreateHardLinkW(target, obj.FullName, IntPtr.Zero);
        }
        catch (Exception e) when (Unavailable(e)) { return false; }
    }

    [SupportedOSPlatform("windows")]
    private bool Protected(FileStream held)
    {
        var acl = held.GetAccessControl();
        if (user != null && !user.Equals(acl.GetOwner(typeof(SecurityIdentifier)))) return false;
        var rules = acl.GetAccessRules(true, false, typeof(SecurityIdentifier));
        return rules.OfType<FileSystemAccessRule>().Any(r => r.IdentityReference is SecurityIdentifier id &&
            id.IsWellKnown(WellKnownSidType.WorldSid) && r.AccessControlType == AccessControlType.Deny &&
            (r.FileSystemRights & Writes) == Writes);
    }

    [SupportedOSPlatform("windows")]
    private void Publish(string source, FileInfo obj, string digest)
    {
        // Never change the permissions of an installation, download, or existing object.
        var temp = new FileInfo(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp"));
        var output = temp.Open(FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                if (user != null)
                {
                    var restricted = new FileSecurity();
                    restricted.SetAccessRuleProtection(true, false);
                    restricted.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
                    temp.SetAccessControl(restricted);
                }
                using var input = File.OpenRead(source);
                input.CopyTo(output);
            }
            // Deny data writes and appends through every link, but allow removing a name.
            var acl = temp.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                Writes, AccessControlType.Deny));
            temp.SetAccessControl(acl);
            if (ServerRuntime.Hash(temp.FullName) != digest) return;
            try { File.Move(temp.FullName, obj.FullName); }
            catch (IOException) when (File.Exists(obj.FullName)) { } // Verify the winning publisher's bytes above.
        }
        finally { File.Delete(temp.FullName); }
    }
}
