using Avalonia.Interactivity;
using FluentAvalonia.UI.Controls;

namespace Runner.App;

public partial class MainWindow
{
    private readonly IFirewall _firewall;
    private int _firewallCheckId;

    private async void CheckFirewall(object? sender, RoutedEventArgs e) => await RefreshFirewallAsync();

    private async Task<FirewallPlan?> RefreshFirewallAsync(bool notifyChange = false)
    {
        var id = ++_firewallCheckId;
        var host = _host;
        FirewallButton.IsEnabled = FirewallCheck.IsEnabled = FirewallDetails.IsVisible = false;
        FirewallStatus.Text = T("正在检查入站规则…", "Checking inbound rules…");
        try
        {
            var plan = await Task.Run(() => _firewall.Inspect(host.DataDir));
            if (_closing || id != _firewallCheckId || host != _host) return null;
            var missing = plan.Missing.Length;
            var blocked = plan.Blocked.Length;
            var message = missing + blocked == 0
                ? T("所需的专用网络规则已齐全。", "All required private network rules are in place.")
                : T($"待添加 {missing} 条，阻止 {blocked} 条。", $"Missing {missing} · Blocked {blocked}");
            if (blocked != 0)
                message += T(" 已跳过受阻项目，请在高级防火墙设置中检查。",
                    " Blocked items were skipped. Review them in Advanced Firewall settings.");
            if (!plan.PrivateActive)
                message += T(" 当前未连接专用网络，这些规则暂不生效。",
                    " No private network is active. These rules will only apply on private networks.");
            FirewallStatus.Text = message;
            string State(FirewallTarget target) => plan.Blocked.Contains(target) ? T("阻止", "Blocked")
                : plan.Missing.Contains(target) ? T("待添加", "Missing") : T("已允许", "Allowed");
            FirewallPaths.Text = string.Join("\n\n", plan.Targets.GroupBy(t => t.Program).Select(group =>
                string.Join("   ·   ", group.Select(t => $"{t.Label}   {State(t)}")) + "\n" + group.Key));
            FirewallDetails.IsVisible = true;
            FirewallButton.IsEnabled = missing > 0;
            if (notifyChange && missing + blocked > 0 && !Alert.IsOpen)
            {
                Alert.Message = T("测试运行时已更新。请在「设置 → Windows 防火墙」检查新路径的入站规则。",
                    "The test runtime has changed. Check the new paths in Settings → Windows Firewall.");
                Alert.Severity = InfoBarSeverity.Informational;
                Alert.IsOpen = true;
            }
            return plan;
        }
        catch (Exception ex)
        {
            if (id == _firewallCheckId)
                FirewallStatus.Text = T("无法检查防火墙。", "Could not check the firewall. ") + ex.Message;
            return null;
        }
        finally
        {
            if (id == _firewallCheckId) FirewallCheck.IsEnabled = true;
        }
    }

    private async void ConfigureFirewall(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var plan = await RefreshFirewallAsync();
        if (plan == null || plan.Missing.Length == 0) return;
        var programs = string.Join("\n\n", plan.Missing.GroupBy(t => t.Program).Select(group =>
            string.Join(" / ", group.Select(t => t.Label)) + "\n" + group.Key));
        if (!await Confirm(T("添加防火墙规则？", "Add firewall rules?"),
            T("仅允许专用网络本地子网的入站连接。保留已有规则。请核对程序路径，确认后 Windows 将请求管理员权限。",
              "Allow inbound traffic only from the local subnet on private networks. Existing rules are kept. Check the paths before approving administrator access.")
            + "\n\n" + programs, T("添加规则", "Add rules"))) return;

        FirewallPlan? result;
        bool completed;
        try { completed = await Task.Run(() => _firewall.Configure(_host.DataDir, plan)); }
        finally { result = await RefreshFirewallAsync(); }
        if (!completed)
        {
            FirewallStatus.Text = T("已取消管理员授权。", "Administrator approval cancelled. ") + FirewallStatus.Text;
            return;
        }
        if (result == null || result.Missing.Length > 0)
            throw new InvalidOperationException(T("无法确认所有新增规则，请重新检查。", "Could not verify all new rules. Check again."));
        if (result.Blocked.Length != 0)
        {
            Alert.Message = T("已补齐缺失规则。已有的阻止规则仍然有效。",
                "Missing rules added. Existing block rules still apply.");
            Alert.Severity = InfoBarSeverity.Warning;
            Alert.IsOpen = true;
            return;
        }
        Success(T("已核对专用网络防火墙规则。", "Private network firewall rules verified."));
    });
}
