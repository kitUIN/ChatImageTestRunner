using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using Runner.Core;
using Runner.Minecraft;
using Runner.Worker;

namespace Runner.App;

internal record FirewallTarget(string Program, ProtocolType Protocol)
{
    public string Label => $"{Path.GetFileName(Program)} {Protocol.ToString().ToUpperInvariant()}";
}

internal record FirewallPlan(FirewallTarget[] Targets, FirewallTarget[] Missing, FirewallTarget[] Blocked,
    bool PrivateActive)
{
    public string Digest => Protocol.Digest(Missing);
}

internal interface IFirewall
{
    FirewallPlan Inspect(string dataDir);
    bool Configure(string dataDir, FirewallPlan plan);
}

internal sealed class WindowsFirewall : IFirewall
{
    private const string Helper = "--runner-firewall-helper";
    private const int Private = 2, Inbound = 1, Allow = 1, AnyProtocol = 256;
    private const string Subnet = "LocalSubnet";

    internal static FirewallTarget[] Targets(string app, string dataDir)
    {
        ValidatePath(app);
        ValidatePath(dataDir);
        if (FileVersionInfo.GetVersionInfo(app).ProductName != "Runner.App")
            throw new InvalidOperationException("请从 Runner.App.exe 启动桌面程序。");

        // Use the pinned path even before the first cache fill. Never scan for other JDKs.
        var java = BootExecutor.JavaPath(dataDir);
        if (File.Exists(java))
        {
            var expected = ForgeRuntime.Files.Single(f => f.Path == "java/bin/java.exe");
            using var file = File.OpenRead(java);
            if (file.Length != expected.Size || Convert.ToHexStringLower(SHA256.HashData(file)) != expected.Sha256)
                throw new InvalidDataException("测试 Java 校验失败，请清理运行缓存后重试。");
        }
        List<FirewallTarget> targets = [new(app, ProtocolType.Tcp),
            new(java, ProtocolType.Tcp), new(java, ProtocolType.Udp)];
        var dir = Path.GetDirectoryName(app)!;
        // Support both side-by-side installs and the App/ + Cli/ layout from Publish.ps1.
        var cli = Path.Combine(dir, "Runner.Cli.exe");
        if (!File.Exists(cli) && Path.GetFileName(dir).Equals("App", StringComparison.OrdinalIgnoreCase))
            cli = Path.GetFullPath(Path.Combine(dir, "..", "Cli", "Runner.Cli.exe"));
        if (File.Exists(cli))
        {
            ValidatePath(cli);
            if (FileVersionInfo.GetVersionInfo(cli).ProductName == "Runner.Cli")
                targets.Add(new(cli, ProtocolType.Tcp));
        }
        return targets.ToArray();
    }

    private static void ValidatePath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") || path.AsSpan(2).Contains(':') ||
            path.IndexOfAny(['%', '*', '?', '"', '\r', '\n']) >= 0 || Path.GetFullPath(path) != path ||
            new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new ArgumentException("防火墙规则需要本机绝对路径。");
        for (string? part = path; part != null; part = Path.GetDirectoryName(part))
            if (File.GetAttributes(part).HasFlag(FileAttributes.ReparsePoint))
                throw new ArgumentException("防火墙路径不能包含符号链接或目录联接。");
    }

    internal record Rule(string Program, int Protocol, bool Enabled, int Direction, int Profiles, int Action,
        string? RemoteAddresses, bool Restricted);

    internal static FirewallPlan Plan(FirewallTarget[] targets, IEnumerable<Rule> rules, bool privateActive)
    {
        HashSet<FirewallTarget> allowed = [], blocked = [];
        foreach (var rule in rules)
        {
            if (!rule.Enabled || rule.Direction != Inbound || (rule.Profiles & Private) == 0) continue;
            foreach (var target in targets)
            {
                if (!target.Program.Equals(rule.Program, StringComparison.OrdinalIgnoreCase) ||
                    (rule.Protocol != AnyProtocol && rule.Protocol != (int)target.Protocol)) continue;
                // An explicit deny takes precedence. Don't try to override it or change the user's rules.
                if (rule.Action != Allow) blocked.Add(target);
                else if (!rule.Restricted && (rule.RemoteAddresses == "*" ||
                    string.Equals(rule.RemoteAddresses, Subnet, StringComparison.OrdinalIgnoreCase)))
                    allowed.Add(target);
            }
        }
        return new(targets, targets.Except(allowed).Except(blocked).ToArray(), blocked.ToArray(), privateActive);
    }

    [SupportedOSPlatform("windows")]
    private static dynamic Com(string progId) =>
        Activator.CreateInstance(Type.GetTypeFromProgID(progId, throwOnError: true)!)!;

    internal static IEnumerable<Rule> ReadRules(IEnumerable rules, FirewallTarget[] targets)
    {
        var paths = targets.Select(t => t.Program).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (dynamic rule in rules)
        {
            string? program = rule.ApplicationName;
            if (program == null || !paths.Contains(program)) continue;
            int protocol = rule.Protocol;
            if (protocol is not (AnyProtocol or 6 or 17)) continue;
            bool restricted = (protocol != AnyProtocol && (rule.LocalPorts != "*" || rule.RemotePorts != "*")) ||
                rule.LocalAddresses != "*" || !string.IsNullOrEmpty((string?)rule.ServiceName) ||
                rule.Interfaces != null || rule.InterfaceTypes != "All";
            yield return new(program, protocol, rule.Enabled, rule.Direction, rule.Profiles, rule.Action,
                rule.RemoteAddresses, restricted);
        }
    }

    public FirewallPlan Inspect(string dataDir)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return ReadPolicy(Targets(Environment.ProcessPath!, dataDir));
    }

    [SupportedOSPlatform("windows")]
    internal static FirewallPlan ReadPolicy(FirewallTarget[] targets)
    {
        dynamic policy = Com("HNetCfg.FwPolicy2");
        bool active = ((int)policy.CurrentProfileTypes & Private) != 0;
        if (active && (int)policy.LocalPolicyModifyState != 0)
            throw new InvalidOperationException("系统防火墙策略限制了本机入站规则，请联系管理员。");
        return Plan(targets, ReadRules((IEnumerable)policy.Rules, targets), active);
    }

    [SupportedOSPlatform("windows")]
    private static object CreateRule(FirewallTarget target)
    {
        dynamic rule = Com("HNetCfg.FwRule");
        rule.Name = $"ChatImage Test Runner - {target.Label} ({Protocol.Digest(target)[..10]})";
        rule.ApplicationName = target.Program;
        rule.Protocol = (int)target.Protocol;
        rule.Direction = Inbound;
        rule.Profiles = Private;
        rule.RemoteAddresses = Subnet;
        rule.Action = Allow;
        rule.Enabled = true;
        return rule;
    }

    // The elevated scan must agree with the list the user saw before UAC.
    [SupportedOSPlatform("windows")]
    internal static bool AddMissing(FirewallPlan plan, string approvedDigest, Action<object> add)
    {
        if (plan.Digest != approvedDigest) return false;
        foreach (var target in plan.Missing) add(CreateRule(target));
        return true;
    }

    public bool Configure(string dataDir, FirewallPlan plan)
    {
        if (plan.Missing.Length == 0) return true;
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory,
            ArgumentList = { Helper, dataDir, plan.Digest }
        };
        try
        {
            using var process = Process.Start(start) ?? throw new IOException("无法启动防火墙配置程序。");
            if (!process.WaitForExit(TimeSpan.FromSeconds(45)))
                throw new TimeoutException("等待防火墙配置超时，请稍后重新检查。");
            if (process.ExitCode == 2)
                throw new InvalidOperationException("待添加的规则已变化，请核对后重试。");
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"配置未完成，请重新检查规则和系统策略。({process.ExitCode})");
            return true;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return false; }
    }

    // This process does not open the data store, start a worker or accept a list of programs.
    internal static bool TryRunHelper(string[] args, out int exitCode)
    {
        exitCode = 1;
        if (args.FirstOrDefault() != Helper) return false;
        if (!OperatingSystem.IsWindows() || args.Length != 3 || !Protocol.IsSha(args[2])) return true;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return true;
            var plan = new WindowsFirewall().Inspect(args[1]);
            dynamic rules = Com("HNetCfg.FwPolicy2").Rules;
            exitCode = AddMissing(plan, args[2], rule => rules.Add(rule)) ? 0 : 2;
        }
        catch (Exception ex) { exitCode = ex.HResult; }
        return true;
    }
}
