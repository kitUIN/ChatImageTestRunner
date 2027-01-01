using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using Runner.Reporting;
using Runner.Services;
using Runner.Services.Suites;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(Runner.App.Tests.DesktopTests))]

namespace Runner.App.Tests;

public sealed partial class DesktopTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("RunnerDesktop-");
    private const string Loopback = "https://127.0.0.1:0";

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    public void Dispose() => root.Delete(true);

    [Fact]
    public void ProjectsAreRecentUniqueAndBounded()
    {
        var prefs = new Preferences();
        for (int i = 0; i < 15; i++) prefs.RememberProject(Path.Combine(root.FullName, $"app-{i}"));
        var last = Path.Combine(root.FullName, "app-5");
        prefs.RememberProject(last + Path.DirectorySeparatorChar);
        prefs.Save(root.FullName);
        var restored = Preferences.Load(root.FullName);
        Assert.Equal(12, restored.RecentProjects.Length);
        Assert.Equal(last, restored.Project);
        Assert.Equal(last, restored.RecentProjects[0]);
        Assert.Equal(12, restored.RecentProjects.Distinct().Count());
    }

    private async Task CheckCompatibilityPreview(MainWindow window, Dashboard ui, string data)
    {
        string csv = Path.Combine(root.CreateSubdirectory("docs").FullName, "ChatImage-Compatibility-Plan.csv");
        root.CreateSubdirectory("2.0.0");
        string manifest = Path.Combine(root.FullName, "builds.json");
        string inventory = Path.Combine(root.FullName, "inventory.json");
        File.WriteAllText(csv, "plan_id,kind,runtime_mc,server,build,screening,server_target,conditions,cases,client_refs\n" +
            "V09,native,1.20.1,Fabric,0.20.1,候选,Styled Chat 2.2.4,,K14,V09\n");
        File.WriteAllText(manifest, """{"protocol":2,"version":"2.0.0","code_version":"2.0.0","targets":{"x":{}}}""");
        File.WriteAllText(inventory, "{}");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        window.CompatManifest.Text = manifest;
        window.CompatInventory.Text = inventory;
        window.CompatIds.Text = "V09";
        Click(window.PreviewCompat);
        while (ui.Busy) await Task.Delay(30, timeout.Token);
        Assert.Contains("BLOCKED 1", window.CompatStatus.Text);
        Assert.Contains("V09", window.CompatStatus.Text);
        Assert.Equal(inventory, Preferences.Load(data).CompatInventory);
        Click(window.StartCompat);
        Assert.Contains("授权", window.Alert.Message);
        Assert.False(Directory.Exists(Path.Combine(data, "instances")));
        Assert.False(Directory.Exists(Path.Combine(data, "reports")));
    }

    [AvaloniaFact]
    public async Task ControllerAndWorkerRoundTrip()
    {
        var data = Path.Combine(root.FullName, "desktop");
        await using var peer = new RunnerHost(Path.Combine(root.FullName, "peer"), localEnabled: false);
        var host = new RunnerHost(data, localEnabled: false, deferController: true);
        new Preferences { FirewallRuntime = "previous-runtime" }.Save(data);
        var firewall = new TestFirewall();
        var window = new MainWindow(host, firewall);
        var ui = Assert.IsType<Dashboard>(window.DataContext);
        try
        {
            window.Show();
            await Until(() => window.Welcome.IsEffectivelyVisible);
            Click(window.ControllerRole);
            if (OperatingSystem.IsWindows())
            {
                await Until(() => window.Alert.IsOpen);
                Assert.Contains("运行时已更新", window.Alert.Message);
                Assert.Equal(0, firewall.Requests);
            }
            Assert.True(host.LocalEnabled);
            Assert.False(ui.Listening);
            Assert.False(host.EulaAccepted);
            Assert.False(window.AllowServer.IsEnabled);
            Assert.False(window.AllowNetwork.IsEnabled);
            window.Permissions.IsExpanded = true;
            await Until(() => window.Consent.IsEffectivelyVisible);
            Click(window.Consent);
            await Dismiss(ContentDialogResult.None);
            await Until(() => !ui.Busy);
            Assert.False(host.EulaAccepted);
            window.AllowClient.IsChecked = false;
            Assert.False(host.AllowClient);
            window.AllowClient.IsChecked = true;
            window.Local.IsChecked = false;
            Assert.False(host.LocalEnabled);
            window.Navigation.SelectedItem = window.PlanItem;
            Assert.Equal(["boot"], window.Plan.ReadPlan().Cases);
            window.Plan.Mode.SelectedIndex = 1;
            Click(window.Plan.PreviewButton);
            Assert.True(window.Plan.PlanPreview.IsVisible);
            Assert.Equal(36, window.Plan.ReadPlan().Cases.Length);
            window.Plan.Mode.SelectedIndex = 2;
            Assert.Equal(Reports.Plan("release", []).Sessions.Count, window.Plan.ReadPlan().Sessions.Count);
            window.Plan.Selection.SelectedIndex = 1;
            Assert.Throws<InvalidOperationException>(() => window.Plan.ReadPlan());
            var network = window.Plan.Choices.Children.OfType<CheckBox>().Single(c => c.Content?.ToString() == "N06");
            network.IsChecked = true;
            Assert.Equal(Reports.Plan("release", ["N06"]).Cases, window.Plan.ReadPlan().Cases);
            window.Plan.Mode.SelectedIndex = 0;
            window.Plan.Selection.SelectedIndex = 2;
            window.Plan.Paths.Text = "README.md";
            Click(window.Plan.RunButton);
            Assert.True(window.Plan.ReadPlan().NoChanges);
            window.Plan.Paths.Text = "tests/clients/forge.py";
            Click(window.Plan.PreviewButton);
            Assert.Equal(Reports.Plan("fast", [], ["tests/clients/forge.py"]).Cases, window.Plan.ReadPlan().Cases);
            Assert.Empty(host.Jobs);
            Assert.Empty(host.Batches);
            Assert.False(Directory.Exists(Path.Combine(data, "instances")));
            window.Navigation.SelectedItem = window.NodesItem;
            window.ListenUrl.Text = Loopback;
            Click(window.ListenButton);
            await Until(() => ui.Listening);
            Click(window.NewCode);
            await peer.PairAsync(ui.Address, ui.Fingerprint, window.PairCode.Text!, "Peer");
            peer.StartWorker();
            await Until(() => ui.Devices.Count == 1 && ui.Devices[0].Status != "离线");
            Assert.False(window.Issued.IsVisible);
            await ClickRowButton("撤销配对");
            await Dismiss(ContentDialogResult.Primary);
            await Until(() => !ui.HasDevices && !ui.Busy);

            // The empty project forces admission to fail before provisioning or launching Java.
            window.Navigation.SelectedItem = window.ProjectsItem;
            ui.Project = root.FullName;
            Click(window.Remember);
            Assert.Equal(root.FullName, Assert.Single(Preferences.Load(data).RecentProjects));
            window.Navigation.SelectedItem = window.BuildItem;
            await CheckCompatibilityPreview(window, ui, data);
            Click(window.VerifyArtifacts);
            await Until(() => !ui.Busy && window.Alert.IsOpen);
            window.Navigation.SelectedItem = window.OverviewItem;
            Assert.Equal(root.FullName, window.Project.Text);
            Click(window.QueueBoot);
            await Until(() => ui.Jobs.FirstOrDefault()?.Job.Status == "BLOCKED");
            await ClickRowButton("报告", typeof(JobRow));
            await Dismiss(ContentDialogResult.None);
            // Reuse the live window. FluentAvalonia's Windows manager requires a unique native window handle.
            await ComparePlanAndRun(window, ui, "fast", ["boot", "media"]);
            await ComparePlanAndRun(window, ui, "full", []);
            await ComparePlanAndRun(window, ui, "release", []);
            await CheckJsonPlan();
            Assert.False(Directory.Exists(Path.Combine(data, "instances")));
            window.Navigation.SelectedItem = window.SettingsItem;
            if (OperatingSystem.IsWindows())
            {
                await Until(() => window.FirewallButton.IsEffectivelyEnabled);
                Assert.Contains(Worker.BootExecutor.JavaPath(data), window.FirewallPaths.Text);
                Assert.Equal(0, firewall.Requests);
                Click(window.FirewallButton);
                await Dismiss(ContentDialogResult.None);
                await Until(() => !ui.Busy);
                Assert.Equal(0, firewall.Requests);
                Click(window.FirewallButton);
                await Dismiss(ContentDialogResult.Primary);
                await Until(() => !ui.Busy);
                Assert.Equal(1, firewall.Requests);
                Assert.Contains("已取消", window.FirewallStatus.Text);
                firewall.Approve = true;
                Click(window.FirewallButton);
                await Dismiss(ContentDialogResult.Primary);
                await Until(() => !ui.Busy);
                Assert.Equal(2, firewall.Requests);
                Assert.Equal(Minecraft.ForgeRuntime.LockSha256, Preferences.Load(data).FirewallRuntime);
                Assert.False(window.FirewallButton.IsEnabled);
                Assert.Contains("已齐全", window.FirewallStatus.Text);
                Click(window.FirewallCheck);
                await Until(() => window.FirewallCheck.IsEnabled);
                Assert.Equal(2, firewall.Requests);
            }
            window.Motion.IsChecked = true;
            Assert.True(ui.ReducedMotion);
            window.UpdateSettings.IsExpanded = true;
            await Until(() => window.UpdateButton.IsEffectivelyVisible);
            window.UpdateDigest.Text = "invalid";
            Click(window.UpdateButton);
            await Until(() => !ui.Busy && window.Alert.IsOpen);
            Assert.Equal(InfoBarSeverity.Error, window.Alert.Severity);
            Assert.False(Directory.Exists(Path.Combine(data, "updates")));

            await ReturnToRoles();
            await peer.ListenAsync(Loopback);
            firewall.Installed = false;
            Click(window.WorkerRole);
            if (OperatingSystem.IsWindows())
            {
                window.Navigation.SelectedItem = window.SettingsItem;
                await Until(() => window.FirewallButton.IsEffectivelyEnabled);
                Assert.Equal(2, firewall.Requests);
                window.Navigation.SelectedItem = window.OverviewItem;
            }
            window.RemoteAddress.Text = $"{peer.Address}#sha256={peer.Fingerprint}";
            await Until(() => window.RemoteFingerprint.Text == peer.Fingerprint);
            var code = peer.CreatePairingCode();
            window.RemoteCode.Text = code;
            window.Memory.Value = 5120;
            Click(window.PairButton);
            await Until(() => ui.Paired && peer.Devices.FirstOrDefault()?.Status == "空闲");
            window.Accept.IsChecked = false;
            await Until(() => peer.Devices[0].Status == "暂停接单");
            var settings = Preferences.Load(data);
            Assert.Equal("worker", settings.Role);
            Assert.Equal(5120, settings.MemoryMb);
            Assert.True(settings.Paused);
            Assert.DoesNotContain(code, File.ReadAllText(Path.Combine(data, "desktop.json")));

            // Switching roles disposes the host, reopens the local store and loads the device credential.
            await ReturnToRoles();
            Click(window.WorkerRole);
            await Until(() => ui.Paired && ui.WorkerStatus == "已暂停接单");
            window.Accept.IsChecked = true;
            await Until(() => peer.Devices[0].Status == "空闲");
        }
        finally
        {
            await window.ShutdownAsync();
        }

        async Task CheckJsonPlan()
        {
            window.Local.IsChecked = true;
            int prior = host.Batches.Count;
            string path = Path.Combine(root.FullName, "plan.json");
            File.WriteAllText(path, """
                {"version":1,"name":"smoke","tasks":[
                    {"id":"network","kind":"check","mode":"full","cases":["N01"]},
                    {"id":"docs","kind":"check","mode":"fast","changedPaths":["README.md"]}]}
                """);
            window.Navigation.SelectedItem = window.PlanItem;
            window.SuitePanel.IsExpanded = true;
            window.SuiteFile.Text = path;
            await Until(() => window.PreviewSuite.IsEffectivelyVisible);
            Assert.False(window.StartSuite.IsEffectivelyEnabled);
            Click(window.PreviewSuite);
            await Until(() => !ui.Busy);
            Assert.Contains("S01, S02, N01", window.SuiteStatus.Text);
            Assert.Contains("NO_CHANGES", window.SuiteStatus.Text);
            Assert.Equal(prior, host.Batches.Count);

            window.Plan.FromSource.IsChecked = true;
            Click(window.StartSuite);
            await Until(() => !ui.Busy);
            Assert.Contains("重新预览", window.Alert.Message);
            window.Plan.FromSource.IsChecked = false;
            Click(window.PreviewSuite);
            await Until(() => !ui.Busy);
            File.WriteAllText(path, SuitePlan.Template);
            Click(window.StartSuite);
            await Dismiss(ContentDialogResult.Primary);
            await Until(() => !ui.Busy);
            Assert.Contains("重新预览", window.Alert.Message);
            Assert.False(window.StartSuite.IsEffectivelyEnabled);
            Assert.Equal(prior, host.Batches.Count);

            Click(window.PreviewSuite);
            await Until(() => !ui.Busy);
            Assert.Contains("boot", window.SuiteStatus.Text);
            Click(window.StartSuite);
            await Dismiss(ContentDialogResult.Primary);
            await Until(() => !ui.Busy);
            Assert.True(window.OpenSuite.IsVisible, window.Alert.Message);
            Assert.True(File.Exists(window.SuiteStatus.Text!.Split('\n')[^1]));
            Assert.Equal(prior + 1, host.Batches.Count);
            Assert.All(host.Batches, b => Assert.True(b.Finished));
        }

        async Task ClickRowButton(string label, Type? rowType = null)
        {
            // ItemsControl creates its row template on the next layout pass.
            Button? button = null;
            await Until(() => (button = window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && b.Content?.ToString() == label &&
                    (rowType == null || rowType.IsInstanceOfType(b.DataContext)))) != null);
            Click(button!);
        }

        async Task ReturnToRoles()
        {
            window.Navigation.SelectedItem = window.SettingsItem;
            Click(window.ChangeRoleButton);
            await Dismiss(ContentDialogResult.Primary);
            await Until(() => window.Welcome.IsEffectivelyVisible && !ui.Busy);
        }

        async Task Dismiss(ContentDialogResult result)
        {
            ContentDialog? OpenDialog() => window.GetVisualDescendants().OfType<ContentDialog>()
                .SingleOrDefault(d => d.IsEffectivelyVisible);
            await Until(() => OpenDialog() != null);
            OpenDialog()!.Hide(result);
            await Until(() => OpenDialog() == null);
        }

        async Task Until(Func<bool> condition)
        {
            var timer = Stopwatch.StartNew();
            do
            {
                await Task.Delay(30);
                if (condition()) return;
            } while (timer.Elapsed < TimeSpan.FromSeconds(15));
            Assert.Fail($"Desktop operation timed out. {window.Alert.Message}");
        }
    }

    private static void Click(Button button)
    {
        Assert.True(button.IsEffectivelyVisible, button.Name);
        Assert.True(button.IsEffectivelyEnabled, button.Name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private sealed class TestFirewall : IFirewall
    {
        public int Requests;
        public bool Approve, Installed;

        public FirewallPlan Inspect(string dataDir)
        {
            FirewallTarget target = new(Worker.BootExecutor.JavaPath(dataDir), System.Net.Sockets.ProtocolType.Tcp);
            return new([target], Installed ? [] : [target], [], true);
        }

        public bool Configure(string dataDir, FirewallPlan plan)
        {
            Requests++;
            Installed = Approve;
            return Approve;
        }
    }
}
