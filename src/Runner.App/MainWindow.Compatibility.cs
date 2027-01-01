using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Runner.Services.Compatibility;

namespace Runner.App;

public partial class MainWindow
{
    private string? _compatFolder;

    private async void PickCompatFile(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        bool manifest = sender == PickManifest;
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = manifest ? T("选择发行清单", "Choose a release manifest") : T("选择环境清单", "Choose a runtime inventory"),
            FileTypeFilter = [new FilePickerFileType("JSON") { Patterns = [manifest ? "*-builds.json" : "*.json"] }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
            (manifest ? CompatManifest : CompatInventory).Text = path;
    });

    private void OpenCompatReport(object? sender, RoutedEventArgs e)
    {
        if (_compatFolder != null) OpenPath(_compatFolder);
    }

    private void ShowCompat(CompatSummary summary, string resources = "")
    {
        if (summary.Batch != _settings.CompatBatchId)
        {
            _settings.CompatBatchId = CompatBatchId.Text = summary.Batch;
            Save();
        }
        _compatFolder = Path.GetDirectoryName(summary.ReportPath);
        OpenCompat.IsVisible = true;
        CompatStatus.Text = $"{summary.Status}    {summary.Batch}\n" +
            $"PASS {summary.Passed}    FAIL {summary.Failed}    PARTIAL {summary.Partial}    BLOCKED {summary.Blocked}\n" +
            $"RUNNING {summary.Running}    NOT_RUN {summary.NotRun}    CANCELLED {summary.Cancelled}    " +
            $"{T("峰值", "Peak")} {summary.PeakParallel}\n{resources}{summary.StopReason}";
    }

    private async void RunCompat(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var project = SelectedProject();
        bool preview = sender == PreviewCompat;
        string? resume = sender == ResumeCompat ? CompatBatchId.Text?.Trim() ?? "" : null;
        if (resume == "") throw new ArgumentException(T("请填写原批次编号。", "Enter the previous batch ID."));
        if (!preview && (!_host.LocalEnabled || !_host.EulaAccepted || !_host.AllowServer))
            throw new InvalidOperationException(T("请在本机启用参与测试并确认专服授权。", "Enable local tests and authorize dedicated servers first."));
        string manifest = _settings.CompatManifest = CompatManifest.Text?.Trim() ?? "";
        string inventory = _settings.CompatInventory = CompatInventory.Text?.Trim() ?? "";
        string ids = _settings.CompatIds = CompatIds.Text?.Trim() ?? "";
        if (manifest == "" || inventory == "") throw new ArgumentException(T("请选择两份清单。", "Choose both JSON files."));
        int maximum = Math.Min((int)(CompatLimit.Value ?? 8), _host.MemoryLimitMb / 2560);
        if (maximum < 1 && !preview)
            throw new InvalidOperationException(T("本机内存预算至少需要 2,560 MiB。", "Set a local budget of at least 2,560 MiB."));
        Save();
        using var cancel = _buildCancellation = new CancellationTokenSource();
        StopCompat.IsVisible = true;
        OpenCompat.IsVisible = false;
        CompatStatus.Text = T("正在核对兼容计划、成品和运行环境…", "Checking plan, release and runtime files…");
        try
        {
            var plan = await Task.Run(() => CompatPlan.Load(Path.Combine(project, "docs", "ChatImage-Compatibility-Plan.csv"),
                manifest, inventory, ids == "" ? null : ids, cancel.Token));
            string Capacity(CompatCapacity c, int limit) =>
                $"{T("当前上限", "Current limit")} {limit}    CPU {c.CpuPercent:F1}%    {T("可用内存", "Free RAM")} {c.FreeMb:N0} MiB";
            if (preview)
            {
                var (resources, limit) = await CompatBatch.PreviewAsync(_host.DataDir, maximum, cancel.Token);
                CompatStatus.Text = $"READY {plan.Ready}    BLOCKED {plan.Blocked}    {Capacity(resources, limit)}\n" +
                    string.Join('\n', plan.Items.Select(item =>
                        $"{item.Id}    {item.Server} {item.Minecraft}    {item.Blocker ?? item.Scope}"));
                return;
            }
            bool retry = resume != null && RetryCompat.IsChecked == true;
            var progress = new Progress<CompatProgress>(p =>
            {
                if (_buildCancellation == cancel) ShowCompat(p.Summary, Capacity(p.Resources, p.Limit));
            });
            var result = await Task.Run(() => CompatBatch.RunAsync(_host, plan, maximum, TimeSpan.FromMinutes(150),
                resume, retry, cancel.Token, progress));
            ShowCompat(result);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            CompatStatus.Text = T("已取消预检。", "Preflight cancelled.");
        }
        catch
        {
            CompatStatus.Text = T("兼容测试未完成。", "Compatibility run incomplete.");
            throw;
        }
        finally
        {
            StopCompat.IsVisible = false;
            _buildCancellation = null;
        }
    });
}
