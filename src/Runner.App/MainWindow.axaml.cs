using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FluentAvalonia.Core;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Windowing;
using Runner.Services;

namespace Runner.App;

public partial class MainWindow : AppWindow
{
    private RunnerHost _host;
    private readonly Preferences _settings;
    private readonly Dashboard _model = new();
    private readonly DispatcherTimer _refresh = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Bitmap _logo;
    private readonly bool _animations = FAUISettings.AreAnimationsEnabled();
    private TrayIcon? _tray;
    private bool _ready, _closing, _dialogOpen, _replacePairing;
    private DateTime _codeExpires;
    private int _readerTicks;

    public MainWindow() : this(new RunnerHost(((App)Application.Current!).DataDirectory,
        localEnabled: false, deferController: true)) { }

    internal MainWindow(RunnerHost host, IFirewall? firewall = null)
    {
        _host = host;
        _firewall = firewall ?? new WindowsFirewall();
        var settings = _settings = Preferences.Load(host.DataDir);
        ((App)Application.Current!).SetTheme(settings);
        Language.Apply(settings.English);
        InitializeComponent();
        FirewallCard.IsVisible = OperatingSystem.IsWindows();
        DataContext = _model;
        using var stream = AssetLoader.Open(new Uri("avares://Runner.App/Assets/Runner.png"));
        Icon = _logo = new Bitmap(stream);

        _model.Project = settings.Project;
        CompatManifest.Text = settings.CompatManifest;
        CompatInventory.Text = settings.CompatInventory;
        CompatIds.Text = settings.CompatIds;
        CompatBatchId.Text = settings.CompatBatchId;
        ProjectHistory.ItemsSource = settings.RecentProjects;
        Plan.SetLanguage(settings.English);
        Plan.Submitted += QueuePlan;
        Plan.InvalidInput += Error;
        DeviceName.Text = settings.Name;
        try { ListenUrl.ItemsSource = LocalUrls(); }
        catch (NetworkInformationException) { ListenUrl.ItemsSource = new[] { "https://127.0.0.1:7443" }; }
        ListenUrl.Text = settings.ListenUrl;
        ListenUrl.GotFocus += (_, _) => ListenUrl.IsDropDownOpen = true;
        Local.IsChecked = settings.LocalEnabled;
        Accept.IsChecked = !settings.Paused;
        Memory.Value = settings.MemoryMb;
        ThemeMode.SelectedIndex = settings.Theme;
        AccentMode.SelectedIndex = settings.Accent;
        Motion.IsChecked = settings.ReduceMotion;
        SetMotion();
        DataPath.Text = host.DataDir;
        SharedRuntime.IsVisible = Minecraft.RuntimeFileStore.ForDirectory(host.DataDir) != null;
        _model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Dashboard.Jobs) or nameof(Dashboard.Batches)) ShowJobs();
        };
        _refresh.Tick += (_, _) => Refresh();
        Opened += (_, _) =>
        {
            _ready = true;
            SetRole(_settings.Role);
        };
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            _tray?.Dispose();
            _logo.Dispose();
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState == WindowState.Minimized && _tray != null)
                Hide();
        };
    }

    private static string[] LocalUrls() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && !ip.Equals(IPAddress.Any))
            .Select(ip => $"https://{ip}:7443").Distinct().ToArray();

    private string T(string chinese, string english) => _settings.English ? english : chinese;

    private void Save()
    {
        try { _settings.Save(_host.DataDir); }
        catch (Exception ex) { Error(ex); }
    }

    private void Error(Exception ex)
    {
        var bar = Welcome.IsVisible ? WelcomeAlert : Alert;
        bar.Message = ex.Message;
        bar.Severity = InfoBarSeverity.Error;
        bar.IsOpen = true;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_model.Busy || _closing) return;
        Alert.IsOpen = false;
        _model.Busy = true;
        try { await action(); }
        catch (Exception ex) { Error(ex); }
        finally
        {
            _model.Busy = false;
            if (Navigation.IsVisible) Refresh();
        }
    }

    private async Task<bool> Confirm(string title, string warning, string proceed)
    {
        if (_dialogOpen) return false;
        _dialogOpen = true;
        try
        {
            var result = await new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = warning, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                PrimaryButtonText = proceed,
                CloseButtonText = T("返回", "Back"),
                DefaultButton = ContentDialogButton.Close
            }.ShowAsync(this);
            return result == ContentDialogResult.Primary;
        }
        finally { _dialogOpen = false; }
    }

    private void ChooseController(object? sender, RoutedEventArgs e) => SetRole("controller");
    private void ChooseWorker(object? sender, RoutedEventArgs e) => SetRole("worker");

    private void SetRole(string role)
    {
        _model.Controller = role == "controller";
        _model.Worker = role == "worker";
        Welcome.IsVisible = !_model.Controller && !_model.Worker;
        Navigation.IsVisible = !Welcome.IsVisible;
        _settings.Role = role;
        _replacePairing = false;
        Alert.IsOpen = WelcomeAlert.IsOpen = false;
        _host.MemoryLimitMb = _settings.MemoryMb;
        _host.Paused = _settings.Paused;
        LoadPermissions();
        _host.LocalEnabled = _model.Controller && _settings.LocalEnabled;
        if (_model.Controller) _host.ResumeController();
        UpdateTray();
        UpdateTitle();
        if (Welcome.IsVisible) return;

        var previousRuntime = _settings.FirewallRuntime;
        if (FirewallCard.IsVisible) _settings.FirewallRuntime = Minecraft.ForgeRuntime.LockSha256;
        Save();
        Navigation.SelectedItem = OverviewItem;
        ShowPage(OverviewItem);
        if (_model.Worker && _host.IsPaired) _host.StartWorker();
        _readerTicks = 0;
        Refresh();
        _refresh.Start();
        if (FirewallCard.IsVisible && previousRuntime is { Length: > 0 } && previousRuntime != _settings.FirewallRuntime)
            _ = RefreshFirewallAsync(notifyChange: true);
    }

    private void UpdateTitle()
    {
        var role = _model.Controller ? T("主节点", "Controller") : T("子节点", "Worker");
        Title = "ChatImage Test Runner" + (Welcome.IsVisible ? "" : "   ·   " + role);
        RoleLabel.Text = role;
        Heading.Text = (Navigation.SelectedItem as NavigationViewItem)?.Content?.ToString() ?? T("主页", "Home");
    }

    private void Navigate(object? sender, NavigationViewSelectionChangedEventArgs e)
    {
        if (_ready && e.SelectedItem is NavigationViewItem item) ShowPage(item);
    }

    private void ShowPage(NavigationViewItem item)
    {
        Heading.Text = item.Content?.ToString() ?? T("主页", "Home");
        Overview.IsVisible = item == OverviewItem;
        Nodes.IsVisible = item == NodesItem;
        ProjectBar.IsVisible = item == ProjectsItem || item == BuildItem || item == PlanItem;
        Remember.IsVisible = Projects.IsVisible = item == ProjectsItem;
        Builds.IsVisible = item == BuildItem;
        SuitePanel.IsVisible = Plan.IsVisible = item == PlanItem;
        Monitor.IsVisible = item == MonitorItem;
        ReportTools.IsVisible = item == ReportsItem;
        JobTitle.IsVisible = Overview.IsVisible;
        Jobs.IsVisible = item == QueueItem || item == HistoryItem || item == MonitorItem || item == ReportsItem
            || (Overview.IsVisible && _model.Controller);
        JobFilter.IsVisible = Jobs.IsVisible && !Overview.IsVisible;
        JobFilter.Text = "";
        Logs.IsVisible = item == LogsItem;
        Storage.IsVisible = item == StorageItem;
        Settings.IsVisible = item == SettingsItem;
        if (Settings.IsVisible)
        {
            Rollback.IsEnabled = OfflineUpdate.CanRollback(_host.DataDir);
            if (FirewallCard.IsVisible) _ = RefreshFirewallAsync();
        }
        Scroll.ScrollToHome();
        Alert.IsOpen = false;
        if (Storage.IsVisible) _readerTicks = 0;
        ShowJobs();
    }

    private void FilterChanged(object? sender, TextChangedEventArgs e)
    {
        if (_ready) ShowJobs();
    }

    private void ShowJobs()
    {
        var jobs = _model.Jobs.AsEnumerable();
        var batches = _model.Batches.AsEnumerable();
        if (JobFilter.IsVisible && JobFilter.Text?.Trim() is { Length: > 0 } term)
        {
            bool Matches(string value) => value.Contains(term, StringComparison.OrdinalIgnoreCase);
            jobs = jobs.Where(row => Matches(row.Job.Id) || Matches(row.Job.BatchId) || Matches(row.Job.Status)
                || Matches(row.Job.Cases) || Matches(row.Step));
            batches = batches.Where(row => Matches(row.Batch.Id) || Matches(row.Title) || Matches(row.Batch.Summary));
        }
        if (Overview.IsVisible) jobs = jobs.Take(3);
        if (Monitor.IsVisible)
        {
            jobs = jobs.Where(row => !row.Job.Finished);
            batches = batches.Where(row => !row.Batch.Finished);
        }
        if (ReportTools.IsVisible)
        {
            jobs = jobs.Where(row => row.HasReport);
            batches = batches.Where(row => row.HasReport);
        }
        JobItems.ItemsSource = jobs;
        BatchItems.ItemsSource = batches;
        Batches.IsVisible = _model.Controller && !Overview.IsVisible && Jobs.IsVisible && batches.Any();
        NoJobs.IsVisible = !jobs.Any() && !Batches.IsVisible;
    }

    private async void Refresh()
    {
        if (_closing) return;
        try
        {
            var devices = _model.Devices;
            _model.Refresh(_host, _replacePairing, _settings.English);
            if (Issued.IsVisible && (DateTime.UtcNow >= _codeExpires || !_model.Listening ||
                _model.Devices.Any(d => devices.All(previous => previous.Id != d.Id))))
            {
                Issued.IsVisible = false;
                PairCode.Text = "";
            }
            if (_readerTicks++ % 10 == 0)
            {
                var host = _host;
                var storage = Storage.IsVisible;
                var summary = await Task.Run(() => (host.EnvironmentSummary, Bytes: storage ? host.CacheBytes : 0));
                if (_closing || _host != host) return;
                _model.EnvironmentSummary = summary.EnvironmentSummary;
                if (storage) _model.CacheSize = $"{summary.Bytes / 1048576.0:N1} MiB";
            }
        }
        catch (Exception ex) { Error(ex); }
    }

    private async void Browse(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var choice = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = T("选择 ChatImage 项目根目录", "Select ChatImage project root")
        });
        if (choice.FirstOrDefault()?.TryGetLocalPath() is { } path)
        {
            SelectProject(path);
        }
    });

    private async void Queue(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        await _host.QueueBootAsync(SelectedProject());
        Navigation.SelectedItem = QueueItem;
    });

    private void LocalChanged(object? sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.LocalEnabled = _host.LocalEnabled = Local.IsChecked == true;
        Save();
    }

    private void AcceptChanged(object? sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.Paused = _host.Paused = Accept.IsChecked != true;
        Save();
    }

    private void MemoryChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (!_ready || Memory.Value is not { } value) return;
        _settings.MemoryMb = _host.MemoryLimitMb = (int)Math.Clamp(value, 1024, 65536);
        Save();
    }

    private async void CancelJob(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: JobRow row }) return;
        await RunAsync(async () =>
        {
            if (await Confirm(T("取消任务？", "Cancel job?"), row.Summary, T("取消任务", "Cancel job")))
                _host.Cancel(row.Job.Id);
        });
    }

    private async void EnableRemote(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var url = ListenUrl.Text?.Trim() ?? "";
        await _host.ListenAsync(url);
        _settings.ListenUrl = url;
        Save();
    });

    private async void DisableRemote(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (await Confirm(T("关闭远程接入？", "Stop listening?"),
            T("所有远程 Worker 都会断开连接。", "All remote workers will disconnect."), T("关闭接入", "Disconnect")))
            await _host.StopListeningAsync();
    });

    private void CreateCode(object? sender, RoutedEventArgs e)
    {
        try
        {
            PairCode.Text = _host.CreatePairingCode();
            _codeExpires = DateTime.UtcNow.AddMinutes(5);
            Issued.IsVisible = true;
        }
        catch (Exception ex) { Error(ex); }
    }

    private const string PinMarker = "#sha256=";

    private async void CopyInvitation(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (Clipboard is null) throw new IOException(T("剪贴板不可用。", "Clipboard unavailable."));
            // Keep the one-time code out of the clipboard and the address.
            await Clipboard.SetTextAsync(_model.Address + PinMarker + _model.Fingerprint);
            Alert.Message = T("地址和证书指纹已复制。请在 Worker 的地址栏粘贴，并单独输入配对码。",
                "Paste the copied address and fingerprint into the worker’s address field. Enter the pairing code separately.");
            Alert.Severity = InfoBarSeverity.Success;
            Alert.IsOpen = true;
        }
        catch (Exception ex) { Error(ex); }
    }

    private void ReadInvitation(object? sender, TextChangedEventArgs e)
    {
        var input = RemoteAddress.Text?.Trim() ?? "";
        var split = input.IndexOf(PinMarker, StringComparison.Ordinal);
        if (split <= 0) return;
        var pin = input[(split + PinMarker.Length)..];
        if (pin.Length != 64 || !pin.All(char.IsAsciiHexDigit)) return;
        RemoteAddress.Text = input[..split];
        RemoteFingerprint.Text = pin;
    }

    private async void Revoke(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeviceView device }) return;
        await RunAsync(async () =>
        {
            if (await Confirm(T("撤销配对？", "Revoke access?"),
                $"{device.Name}\n{device.Id}", T("撤销配对", "Revoke")))
                _host.Revoke(device.Id);
        });
    }

    private async void Pair(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var name = DeviceName.Text?.Trim() ?? "";
        var address = RemoteAddress.Text?.Trim() ?? "";
        var pin = RemoteFingerprint.Text?.Trim() ?? "";
        var code = RemoteCode.Text?.Trim() ?? "";
        if (new[] { name, address, pin, code }.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException(T("请填写完整的配对信息。", "Complete all pairing fields."));
        try { await _host.PairAsync(address, pin, code, name); }
        catch
        {
            if (_host.IsPaired) _host.StartWorker();
            throw;
        }
        _settings.Name = name;
        RemoteCode.Text = "";
        _replacePairing = BackToWorker.IsVisible = false;
        Save();
        _host.StartWorker();
    });

    private async void StopWorkerJob(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (await Confirm(T("停止当前任务？", "Stop current job?"), _host.WorkerStatus, T("停止", "Stop")))
            _host.StopCurrent();
    });

    private void ChangeRemote(object? sender, RoutedEventArgs e)
    {
        _replacePairing = true;
        _model.Paired = false;
        BackToWorker.IsVisible = true;
        RemoteAddress.Text = RemoteFingerprint.Text = RemoteCode.Text = "";
    }

    private void KeepPairing(object? sender, RoutedEventArgs e)
    {
        _replacePairing = false;
        BackToWorker.IsVisible = false;
        RemoteCode.Text = "";
        Refresh();
    }

    private async void ClearCache(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!await Confirm(T("清理缓存？", "Clear cache?"),
            T("下次测试时需要重新准备运行环境。", "The next test will need to prepare its runtime again."), T("清理", "Clear"))) return;
        await _host.ClearCacheAsync();
        _readerTicks = 0;
    });


    private void OpenEvidence(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: JobRow row }) OpenPath(row.Job.EvidencePath);
    }

    private void OpenData(object? sender, RoutedEventArgs e) => OpenPath(_host.DataDir);

    private bool InsideData(string path)
    {
        var relative = Path.GetRelativePath(_host.DataDir, path);
        return !Path.IsPathRooted(relative) && !relative.StartsWith("..", StringComparison.Ordinal);
    }

    private void OpenPath(string path)
    {
        try
        {
            if (!InsideData(path) || !Directory.Exists(path))
                throw new IOException(T("文件或目录不可用。", "This file or folder is unavailable."));
            Process.Start(new ProcessStartInfo(Path.GetFullPath(path)) { UseShellExecute = true });
        }
        catch (Exception ex) { Error(ex); }
    }

    private void AppearanceChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || ThemeMode.SelectedIndex < 0 || AccentMode.SelectedIndex < 0) return;
        _settings.Theme = ThemeMode.SelectedIndex;
        _settings.Accent = AccentMode.SelectedIndex;
        ((App)Application.Current!).SetTheme(_settings);
        Save();
    }

    private void MotionChanged(object? sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        _settings.ReduceMotion = Motion.IsChecked == true;
        SetMotion();
        Save();
    }

    private void SetMotion()
    {
        _model.ReducedMotion = _settings.ReduceMotion || !_animations;
        FAUISettings.SetAnimationsEnabledAtAppLevel(!_model.ReducedMotion);
    }

    private void SwitchLanguage(object? sender, RoutedEventArgs e)
    {
        _settings.English = !_settings.English;
        Language.Apply(_settings.English);
        Plan.SetLanguage(_settings.English);
        if (Settings.IsVisible && FirewallCard.IsVisible) _ = RefreshFirewallAsync();
        LoadPermissions();
        // Avalonia caches the content of a closed ComboBox until its selection changes.
        ThemeMode.SelectedIndex = AccentMode.SelectedIndex = -1;
        ThemeMode.SelectedIndex = _settings.Theme;
        AccentMode.SelectedIndex = _settings.Accent;
        UpdateTitle();
        UpdateTray();
        Save();
    }

    private async void ChangeRole(object? sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        if (!await Confirm(T("切换角色？", "Switch role?"),
            T("将断开连接并停止本机任务。已配对的设备和缓存会保留。", "This will disconnect and stop local jobs. Pairings and cache will be kept."),
            T("切换", "Switch"))) return;
        _refresh.Stop();
        var folder = _host.DataDir;
        await _host.DisposeAsync();
        _host = new RunnerHost(folder, localEnabled: false, deferController: true);
        Issued.IsVisible = BackToWorker.IsVisible = false;
        PairCode.Text = RemoteCode.Text = "";
        SetRole("");
        Save();
    });

    private void UpdateTray()
    {
        _tray?.Dispose();
        _tray = null;
        if (!_model.Worker || !OperatingSystem.IsWindows()) return;
        var show = new NativeMenuItem(T("打开窗口", "Open"));
        show.Click += (_, _) => ShowMain();
        var exit = new NativeMenuItem(T("退出", "Exit"));
        exit.Click += (_, _) => { ShowMain(); Close(); };
        _tray = new TrayIcon
        {
            Icon = new WindowIcon(_logo),
            ToolTipText = "ChatImage Test Runner · Worker",
            Menu = new NativeMenu { Items = { show, exit } },
            IsVisible = true
        };
        _tray.Clicked += (_, _) => ShowMain();
        TrayIcon.SetIcons(Application.Current!, new TrayIcons { _tray });
    }

    private void ShowMain()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        e.Cancel = true;
        if (_closing || _dialogOpen || _model.Busy) return;
        if (_tray != null || _model.Jobs.Any(j => !j.Job.Finished) || _model.Listening)
        {
            _dialogOpen = true;
            var dialog = new ContentDialog
            {
                Title = T("退出 ChatImage Test Runner？", "Exit ChatImage Test Runner?"),
                Content = T("退出将停止本机任务并断开连接。", "Exiting stops local jobs and disconnects this computer."),
                CloseButtonText = T("返回", "Back"),
                PrimaryButtonText = T("退出", "Exit"),
                SecondaryButtonText = _tray != null ? T("后台运行", "Background") : "",
                DefaultButton = ContentDialogButton.Close
            };
            var result = await dialog.ShowAsync(this);
            _dialogOpen = false;
            if (result == ContentDialogResult.Secondary) Hide();
            if (result != ContentDialogResult.Primary) return;
        }

        await ShutdownAsync();
    }

    internal async Task ShutdownAsync()
    {
        _closing = true;
        _refresh.Stop();
        IsEnabled = false;
        try { await _host.DisposeAsync(); }
        finally
        {
            Closing -= OnClosing;
            Dispatcher.UIThread.Post(Close);
        }
    }
}
