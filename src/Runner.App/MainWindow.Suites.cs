using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Runner.Core;
using Runner.Services.Suites;

namespace Runner.App;

public partial class MainWindow
{
    private sealed record SuiteReview(string Path, SuiteInputs Inputs, string PlanHash, string TasksHash, string? ManifestHash);
    private SuiteReview? _suiteReview;
    private string? _suiteFolder;

    private async void PickSuite(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        bool drivers = sender == PickDrivers;
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = drivers ? T("选择本机驱动登记文件", "Choose a local driver registry") :
                T("选择 JSON 测试计划", "Choose a JSON test plan"),
            FileTypeFilter = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } path)
            (drivers ? MatrixDriversFile : SuiteFile).Text = path;
    });

    private async void SaveSuiteTemplate(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var file = await StorageProvider.SaveFilePickerAsync(new()
        {
            Title = T("保存 JSON 计划模板", "Save JSON plan template"),
            SuggestedFileName = "test-plan.json", DefaultExtension = "json", ShowOverwritePrompt = true,
            FileTypeChoices = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
        });
        if (file?.TryGetLocalPath() is not { } path) return;
        await File.WriteAllTextAsync(path, SuitePlan.Template);
        SuiteFile.Text = path;
        Success(T("模板已保存至 ", "Template saved to ") + path);
    });

    private void SuiteFileChanged(object? sender, TextChangedEventArgs e)
    {
        if (!_ready) return;
        _suiteReview = null;
        StartSuite.IsEnabled = OpenSuite.IsVisible = false;
        SuiteStatus.Text = "";
    }

    private SuiteInputs ReadSuiteInputs()
    {
        static string? LocalPath(string? value) => string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value.Trim());
        int limit = (int)(CompatLimit.Value ?? 8);
        return new(LocalPath(_model.Project), LocalPath(CompatManifest.Text), LocalPath(CompatInventory.Text),
            Build: Plan.FromSource.IsChecked == true, MaxParallel: Math.Max(1, limit), Drivers: LocalPath(MatrixDriversFile.Text));
    }

    private async void RunSuite(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        bool run = sender == StartSuite;
        if (string.IsNullOrWhiteSpace(SuiteFile.Text))
            throw new ArgumentException(T("请选择 JSON 测试计划。", "Choose a JSON test plan."));
        string path = Path.GetFullPath(SuiteFile.Text.Trim());
        var inputs = ReadSuiteInputs();
        var previous = _suiteReview;
        var changed = T("计划或本机设置已变化，请重新预览。", "The plan or local settings changed. Preview again.");
        if (run)
        {
            if (previous == null || previous.Path != path || previous.Inputs != inputs)
            {
                StartSuite.IsEnabled = false;
                _suiteReview = null;
                throw new InvalidOperationException(changed);
            }
            if (!await Confirm(T("运行预览中的 JSON 计划？", "Run the previewed JSON plan?"),
                path + "\n" + inputs.Project, T("运行", "Run"))) return;
        }

        using var cancel = _buildCancellation = new CancellationTokenSource();
        _suiteReview = null;
        StartSuite.IsEnabled = OpenSuite.IsVisible = false;
        StopSuite.IsVisible = true;
        SuiteStatus.Text = T("正在核对计划和本机清单…", "Checking plan and local files…");
        try
        {
            // Re-read after confirmation. Never run tasks different from the reviewed selection.
            var (suite, review) = await Task.Run(() =>
            {
                var loaded = SuiteRun.Load(path, inputs, cancel.Token);
                // Compatibility previews already include the inventory, CSV and release digests.
                string? manifest = loaded.Tasks.Any(task => task.Kind == "inspect")
                    ? Protocol.Hash(File.ReadAllBytes(inputs.Manifest!)) : null;
                return (loaded, new SuiteReview(path, inputs, loaded.PlanSha256, Protocol.Digest(loaded.Tasks), manifest));
            });
            cancel.Token.ThrowIfCancellationRequested();
            if (inputs != ReadSuiteInputs() || run && previous != review)
                throw new InvalidOperationException(changed);
            if (!run)
            {
                SuiteStatus.Text = suite.Name + "\n" + string.Join('\n', suite.Tasks.Select(task =>
                    $"{task.Id}    ·    {task.Kind}    ·    {T("会话", "Sessions")} {task.Sessions}    BLOCKED {task.Blocked}\n" +
                    (task.Matrix is { } matrix
                        ? $"{T("本机已配置", "Configured locally")} {matrix.Ready}/{task.Items.Length}  ·  " +
                            $"{matrix.Plan.Items.Select(i => i.PlanId).Distinct().Count()} {T("行", "rows")}\n" +
                            string.Join("\n", matrix.Missing.GroupBy(p => p.Value).Take(10)
                                .Select(group => $"{group.Count()} × {group.Key}"))
                        : task.Items.Length > 0 ? string.Join(", ", task.Items) : "NO_CHANGES")));
                _suiteReview = review;
                StartSuite.IsEnabled = true;
                return;
            }

            var progress = new Progress<string>(line =>
            {
                if (_buildCancellation == cancel) SuiteStatus.Text = line;
            });
            var result = await Task.Run(() => suite.RunAsync(_host, cancel.Token, progress));
            SuiteStatus.Text = $"{result.Status}    {result.RunId}    {T("退出码", "Exit code")} {result.ExitCode}\n{result.ResultPath}";
            _suiteFolder = Path.GetDirectoryName(result.ResultPath);
            OpenSuite.IsVisible = _suiteFolder != null;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            SuiteStatus.Text = T("已取消。", "Cancelled.");
        }
        catch (Exception ex)
        {
            SuiteStatus.Text = ex.Message;
            throw;
        }
        finally
        {
            StopSuite.IsVisible = false;
            _buildCancellation = null;
        }
    });

    private void OpenSuiteReport(object? sender, RoutedEventArgs e)
    {
        if (_suiteFolder != null) OpenPath(_suiteFolder);
    }
}
