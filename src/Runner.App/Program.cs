using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Media;
using FluentAvalonia.Styling;

namespace Runner.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (WindowsFirewall.TryRunHelper(args, out var code) ||
            Runner.Services.OfflineUpdate.TryRunHelper(args, out code))
        {
            Environment.ExitCode = code;
            return;
        }
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }
}

public partial class App : Application
{
    internal string? DataDirectory { get; private set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var args = desktop.Args ?? [];
            var index = Array.IndexOf(args, "--data-dir");
            try
            {
                if (index >= 0)
                    DataDirectory = index + 1 < args.Length && !string.IsNullOrWhiteSpace(args[index + 1])
                        ? args[index + 1] : throw new ArgumentException("--data-dir 需要指定数据目录。");
                desktop.MainWindow = new MainWindow();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or System.Security.Cryptography.CryptographicException or Microsoft.Data.Sqlite.SqliteException)
            {
                desktop.MainWindow = new Window
                {
                    Title = "ChatImage Test Runner",
                    Width = 520,
                    Height = 240,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    Content = new TextBlock
                    {
                        Margin = new Thickness(24),
                        TextWrapping = TextWrapping.Wrap,
                        Text = "无法打开运行目录。请检查目录权限，并确认其他窗口或命令行没有占用同一目录。\n\n" + ex.Message
                    }
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    public void SetTheme(Preferences settings)
    {
        RequestedThemeVariant = settings.Theme switch
        {
            1 => ThemeVariant.Light,
            2 => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
        var theme = Styles.OfType<FluentAvaloniaTheme>().Single();
        theme.CustomAccentColor = settings.Accent switch
        {
            1 => Color.Parse("#156DA8"),
            2 => Color.Parse("#008172"),
            3 => Color.Parse("#7054BC"),
            _ => null
        };
    }
}
