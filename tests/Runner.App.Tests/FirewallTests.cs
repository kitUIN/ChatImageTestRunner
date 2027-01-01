using System.Net.Sockets;
using Runner.Minecraft;
using Runner.Worker;
using Xunit;
using Rule = Runner.App.WindowsFirewall.Rule;

namespace Runner.App.Tests;

public sealed class FirewallTests
{
    private static readonly FirewallTarget Tcp = new(@"D:\Test\java.exe", ProtocolType.Tcp);
    private static readonly FirewallTarget Udp = new(Tcp.Program, ProtocolType.Udp);
    private static readonly Rule AllowTcp = new(Tcp.Program.ToUpperInvariant(), 6, true, 1, 2, 1, "*", false);

    [Fact]
    public void ChecksPathProfileDirectionProtocolAndScope()
    {
        Rule[] ignored = [
            AllowTcp with { Program = @"D:\Other\java.exe" }, AllowTcp with { Profiles = 4 },
            AllowTcp with { Enabled = false }, AllowTcp with { Direction = 2 },
            AllowTcp with { RemoteAddresses = "10.0.0.1" }, AllowTcp with { Restricted = true }
        ];
        var absent = WindowsFirewall.Plan([Tcp, Udp], ignored, false);
        Assert.False(absent.PrivateActive);
        Assert.Equal([Tcp, Udp], absent.Missing);
        var partial = WindowsFirewall.Plan([Tcp, Udp], [AllowTcp, AllowTcp], true);
        Assert.Equal([Udp], partial.Missing);
        Assert.NotEqual(absent.Digest, partial.Digest);
        var both = AllowTcp with { Protocol = 256, Profiles = 7, RemoteAddresses = "LocalSubnet" };
        var complete = WindowsFirewall.Plan([Tcp, Udp], [both], true);
        Assert.Empty(complete.Missing);
        Assert.True(new WindowsFirewall().Configure("unused", complete)); // No process or UAC.
        var conflict = WindowsFirewall.Plan([Tcp, Udp], [both, AllowTcp with { Action = 0 }], true);
        Assert.Empty(conflict.Missing);
        Assert.Equal([Tcp], conflict.Blocked);
    }

    [Fact]
    public void DiscoversBundledExecutablesAndOnlyThePinnedJavaEvenBeforeDownload()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("Runner FW-");
        try
        {
            var app = Copy("App");
            var data = root.CreateSubdirectory("本机 data").FullName;
            var java = BootExecutor.JavaPath(data);
            Assert.Contains(ForgeRuntime.LockSha256, java);
            Assert.False(File.Exists(java));
            var first = WindowsFirewall.Targets(app, data);
            Assert.Equal([new(app, ProtocolType.Tcp), new(java, ProtocolType.Tcp), new(java, ProtocolType.Udp)], first);
            Assert.False(Directory.Exists(Path.Combine(data, "cache")));
            var cli = Copy("Cli");
            var targets = WindowsFirewall.Targets(app, data);
            Assert.Contains(new FirewallTarget(cli, ProtocolType.Tcp), targets);
            var other = root.CreateSubdirectory("other").FullName;
            Assert.DoesNotContain(WindowsFirewall.Targets(app, other), t => t.Program == java);
            Assert.Throws<ArgumentException>(() => WindowsFirewall.Targets(app, @"\\server\data"));
            Assert.Throws<ArgumentException>(() => WindowsFirewall.Targets(app, "relative"));
            Directory.CreateDirectory(Path.GetDirectoryName(java)!);
            File.WriteAllText(java, "wrong java");
            Assert.Throws<InvalidDataException>(() => WindowsFirewall.Targets(app, data));
        }
        finally { root.Delete(true); }

        string Copy(string name)
        {
            var exe = $"Runner.{name}.exe";
            var path = Path.Combine(root.CreateSubdirectory(name).FullName, exe);
            File.Copy(Path.Combine(AppContext.BaseDirectory, exe), path);
            return path;
        }
    }

    [Fact]
    public void WindowsRuleObjectsRoundTripWithoutAddingToPolicy()
    {
        if (!OperatingSystem.IsWindows()) return;
        FirewallTarget[] targets = [Tcp, Udp];
        var empty = WindowsFirewall.Plan(targets, [], true);
        var partial = WindowsFirewall.Plan(targets, [AllowTcp], true);
        List<object> objects = [];
        Assert.False(WindowsFirewall.AddMissing(empty, partial.Digest, objects.Add));
        Assert.Empty(objects);
        Assert.True(WindowsFirewall.AddMissing(partial, partial.Digest, objects.Add));
        Assert.Equal(17, Assert.Single(WindowsFirewall.ReadRules(objects, targets)).Protocol);
        objects.Clear();
        Assert.True(WindowsFirewall.AddMissing(empty, empty.Digest, objects.Add));
        var rules = WindowsFirewall.ReadRules(objects, targets).ToArray();
        Assert.Equal(2, rules.Length);
        Assert.All(rules, r =>
        {
            Assert.Equal(2, r.Profiles);
            Assert.Equal("LocalSubnet", r.RemoteAddresses);
            Assert.Equal(1, r.Action);
        });
        var plan = WindowsFirewall.Plan(targets, rules, true);
        Assert.Empty(plan.Missing);
        Assert.Empty(plan.Blocked);
        Assert.True(WindowsFirewall.AddMissing(plan, plan.Digest, objects.Add));
        Assert.Equal(2, objects.Count);
    }

    [Fact]
    public void HelperRejectsUnexpectedArgumentsBeforeAccessingFirewall()
    {
        Assert.False(WindowsFirewall.TryRunHelper(["--data-dir", "path"], out _));
        Assert.True(WindowsFirewall.TryRunHelper(["--runner-firewall-helper", "path", "fake.exe"], out var code));
        Assert.NotEqual(0, code);
        Assert.True(WindowsFirewall.TryRunHelper(["--runner-firewall-helper", "path", new string('a', 64),
            "another.exe"], out code));
        Assert.NotEqual(0, code);
    }
}
