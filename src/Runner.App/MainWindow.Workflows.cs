using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FluentAvalonia.UI.Controls;
using Runner.Build;
using Runner.Reporting;
using Runner.Services;

namespace Runner.App;

public partial class MainWindow
{
    private CancellationTokenSource? _buildCancellation;
    private bool _loadingPermissions;

    private void Success(string message)
    {
        Alert.Message = message;
        Alert.Severity = InfoBarSeverity.Success;
        Alert.IsOpen = true;
    }

    private void SelectProject(string path)
    {
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException(T("请先选择 ChatImage 项目目录。", "Choose the ChatImage project folder first."));
        _settings.RememberProject(path);
        _model.Project = _settings.Project;
        ProjectHistory.ItemsSource = _settings.RecentProjects;
        Save();
    }

    private string SelectedProject()
    {
        SelectProject(_model.Project?.Trim() ?? "");
        return _settings.Project;
    }

    private void RememberProject(object? sender, RoutedEventArgs e)
    {
        try { SelectedProject(); }
        catch (Exception ex) { Error(ex); }
    }

    private void UseProject(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: string path }) return;
        try
        {
            SelectProject(path);
            Navigation.SelectedItem = OverviewItem;
        }
        catch (Exception ex) { Error(ex); }
    }

    private void ForgetProject(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: string path }) return;
        _settings.RecentProjects = _settings.RecentProjects.Where(p => p != path).ToArray();
        if (_settings.Project == path) _settings.Project = "";
        if (_model.Project == path) _model.Project = "";
        ProjectHistory.ItemsSource = _settings.RecentProjects;
        Save();
    }

    private async void Build(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var project = SelectedProject();
        using var cancel = _buildCancellation = new CancellationTokenSource();
        var log = new Queue<string>([project]);
        BuildResultPanel.IsVisible = StopBuild.IsVisible = true;
        BuildResultText.Text = project;
        var progress = new Progress<string>(line =>
        {
            if (_buildCancellation != cancel) return;
            log.Enqueue(line);
            if (log.Count > 30) log.Dequeue();
            BuildResultText.Text = string.Join(Environment.NewLine, log);
        });
        try
        {
            var result = sender == Compile
                ? await ForgeBuild.BuildAsync(project, _host.DataDir, progress, cancel.Token)
                : await ForgeBuild.PrepareAsync(project, _host.DataDir, progress, cancel.Token);
            var mode = result.BootOnly
                ? T("仅支持 boot，用例迁移测试需要从源码构建。", "Boot only. Build from source for other cases.")
                : T("已验证驱动与发布包。", "Verified release and driver.");
            BuildResultText.Text = $"{mode}\n\n{result.ReleasePath}\nSHA-256  {result.ReleaseSha256}\n\n" +
                $"{result.DriverPath}\nSHA-256  {result.DriverSha256}\n\nChatImageCode  {result.CoreSha256}";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            BuildResultText.Text += "\n" + T("已停止构建。", "Build stopped.");
        }
        finally
        {
            StopBuild.IsVisible = false;
            _buildCancellation = null;
        }
    });

    private void CancelBuild(object? sender, RoutedEventArgs e) => _buildCancellation?.Cancel();

    private async void InspectReleases(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = T("选择 ChatImage 发行清单", "Choose a ChatImage release manifest"),
            FileTypeFilter = [new FilePickerFileType("ChatImage") { Patterns = ["*-builds.json"] }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path) return;
        using var cancel = _buildCancellation = new CancellationTokenSource();
        BuildResultPanel.IsVisible = StopBuild.IsVisible = true;
        BuildResultText.Text = T("正在校验清单中的 JAR…", "Inspecting the listed JARs…");
        try
        {
            var report = await Task.Run(() => new ReleaseCatalog(path).Check(ct: cancel.Token));
            string title = T($"打包校验通过 {report.Passed} 项，失败 {report.Failed} 项。未启动游戏。",
                $"Packaging checks passed for {report.Passed} targets and failed for {report.Failed}. No game was launched.");
            BuildResultText.Text = string.Join(Environment.NewLine, new[] { title }
                .Concat(report.Errors.Select(row => $"FAIL  {row.Target}  {row.Error}"))
                .Concat(report.Results.Select(row => $"PASS  {row.Target}  {row.Packaging}")));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            BuildResultText.Text = T("已停止校验。", "Inspection cancelled.");
        }
        catch
        {
            BuildResultText.Text = T("无法读取发行清单。", "Could not read the manifest.");
            throw;
        }
        finally
        {
            StopBuild.IsVisible = false;
            _buildCancellation = null;
        }
    });

    private void OpenPlan(object? sender, RoutedEventArgs e) => Navigation.SelectedItem = PlanItem;

    private async void QueuePlan(TestPlan selected) => await RunAsync(async () =>
    {
        var id = await _host.QueuePlanAsync(SelectedProject(), selected, Plan.FromSource.IsChecked == true);
        Navigation.SelectedItem = QueueItem;
        Success(T("已提交批次 ", "Queued batch ") + id);
    });

    private async void CancelBatch(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: BatchRow row }) return;
        await RunAsync(async () =>
        {
            if (await Confirm(T("取消这个批次中的未完成任务？", "Cancel unfinished jobs in this run?"), row.Title,
                T("取消批次", "Cancel run"))) _host.CancelBatch(row.Batch.Id);
        });
    }

    private async void Retry(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: JobRow row }) return;
        await RunAsync(async () =>
        {
            await _host.RetryAsync(row.Job.Id);
            Navigation.SelectedItem = QueueItem;
            Success(T("已提交整个会话重试，先前失败记录仍保留。", "Retrying the session. Previous failures remain on record."));
        });
    }

    private async void Export(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = T("选择脱敏报告和日志的保存目录", "Choose a folder for redacted reports and logs")
        });
        if (folders.FirstOrDefault()?.TryGetLocalPath() is not { } folder) return;
        var path = await _host.ExportAsync(folder);
        Success(T("已导出至 ", "Exported to ") + path);
    });

    private void LoadPermissions()
    {
        _loadingPermissions = true;
        try
        {
            var accepted = _host.EulaAccepted;
            AllowClient.IsChecked = _host.AllowClient = _settings.AllowClient;
            AllowServer.IsEnabled = AllowNetwork.IsEnabled = accepted;
            AllowServer.IsChecked = _host.AllowServer = accepted && _settings.AllowServer;
            AllowNetwork.IsChecked = _host.AllowNetwork = accepted && _settings.AllowNetwork;
            Consent.Content = accepted ? T("撤销 EULA 确认", "Withdraw EULA acceptance") : T("确认 EULA", "Review EULA");
        }
        finally { _loadingPermissions = false; }
    }

    private void PermissionsChanged(object? sender, RoutedEventArgs e)
    {
        if (!_ready || _loadingPermissions) return;
        _settings.AllowClient = _host.AllowClient = AllowClient.IsChecked == true;
        _settings.AllowServer = _host.AllowServer = _host.EulaAccepted && AllowServer.IsChecked == true;
        _settings.AllowNetwork = _host.AllowNetwork = _host.EulaAccepted && AllowNetwork.IsChecked == true;
        Save();
    }

    private async void ChangeConsent(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var wasAccepted = _host.EulaAccepted;
        var confirmed = wasAccepted
            ? await Confirm(T("撤销本机 EULA 确认？", "Withdraw local EULA acceptance?"),
                T("本机会停止接收新的专服和联机任务。", "This device will no longer accept new server or multiplayer jobs."),
                T("撤销确认", "Withdraw"))
            : await Confirm("Minecraft EULA",
                T("请先阅读 https://www.minecraft.net/eula。仅在你本人同意此协议时确认。确认后仍需勾选允许的测试类型。",
                  "Read https://www.minecraft.net/eula first. Only confirm if you agree to the terms. Choose the allowed test types separately."),
                T("我已阅读并同意", "I have read and agree"));
        if (!confirmed) return;
        _host.SetEulaConsent(!wasAccepted);
        _settings.AllowServer = _settings.AllowNetwork = false;
        LoadPermissions();
        Save();
    });

    private async void BrowseUpdate(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new()
        {
            Title = T("选择单文件发布包", "Select a single-file release"),
            FileTypeFilter = [new FilePickerFileType("Runner.App") { Patterns = ["*.exe"] }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } exe)
        {
            UpdatePath.Text = exe;
            UpdateDigest.Text = "";
        }
    });

    private async void ApplyUpdate(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var rollback = sender == Rollback;
        if (_host.Jobs.Any(j => !j.Finished))
            throw new InvalidOperationException(T("请先完成或取消当前任务。", "Complete or cancel all jobs first."));
        var next = rollback ? T("上一个版本", "Previous version") :
            await OfflineUpdate.StageAsync(_host.DataDir, UpdatePath.Text?.Trim() ?? "", UpdateDigest.Text?.Trim() ?? "", CancellationToken.None);
        if (!await Confirm(rollback ? T("回退并重启？", "Roll back and restart?") : T("更新并重启？", "Update and restart?"),
                next, T("确认并重启", "Restart"))) return;
        var local = _host.LocalEnabled;
        var paused = _host.Paused;
        _host.Paused = true;
        _host.LocalEnabled = Navigation.IsEnabled = false;
        try
        {
            if (_host.Jobs.Any(j => !j.Finished))
                throw new InvalidOperationException(T("检测到新任务，请稍后重试。", "A new job arrived. Try again later."));
            await Task.Run(() => OfflineUpdate.ApplyOnExit(_host.DataDir, rollback));
        }
        catch
        {
            _host.Paused = paused;
            _host.LocalEnabled = local;
            Navigation.IsEnabled = true;
            throw;
        }
        await ShutdownAsync();
    });
}
