using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using FluentAvalonia.UI.Controls;
using Runner.Controller;
using Runner.Storage;

namespace Runner.App;

public partial class MainWindow
{
    private async void OpenReport(object? sender, RoutedEventArgs e)
    {
        if (_dialogOpen || sender is not Button button) return;
        var job = (button.DataContext as JobRow)?.Job;
        var batch = (button.DataContext as BatchRow)?.Batch;
        if (job == null && batch == null) return;
        _dialogOpen = true;
        try
        {
            var path = job?.ReportPath ?? batch!.ReportPath;
            if (!InsideData(path) || Path.GetFileName(path) != "report.md" || !File.Exists(path))
                throw new IOException(T("报告不可用。", "Report unavailable."));
            var dir = Path.GetDirectoryName(path)!;
            var json = new FileInfo(Path.Combine(dir, "report.json"));
            if (json.Length > 4 * 1024 * 1024 || json.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException(T("报告过大或路径无效。", "Report too large or path invalid."));
            using var report = JsonDocument.Parse(await File.ReadAllBytesAsync(json.FullName));
            var summary = report.RootElement;
            var plan = summary.GetProperty("plan");
            var content = new StackPanel { Spacing = 10 };
            content.Children.Add(new TextBlock
            {
                Text = $"Minecraft {plan.GetProperty("runtime_mc")}    /    Forge {plan.GetProperty("loader_version")}    /    Java {plan.GetProperty("java")}",
                Classes = { "detail" }
            });
            content.Children.Add(new TextBlock
            {
                Text = $"{plan.GetProperty("mode")}   ·   {T("用例", "Cases")} {summary.GetProperty("expected")}   ·   " +
                    $"{T("缺失", "Incomplete")} {summary.GetProperty("incomplete")}   ·   {T("退出码", "Exit code")} {summary.GetProperty("exit_code")}",
                TextWrapping = TextWrapping.Wrap
            });
            foreach (var error in summary.GetProperty("errors").EnumerateArray())
                content.Children.Add(new TextBlock { Text = error.GetString(), TextWrapping = TextWrapping.Wrap });

            var framePath = job is { Status: "PASS", EvidencePath.Length: > 0 }
                ? Path.Combine(job.EvidencePath, "boot.png") : null;
            using var frame = framePath != null && InsideData(framePath) && File.Exists(framePath)
                ? LoadFrame(framePath) : null;
            if (frame is not null) content.Children.Add(new Image { Source = frame, MaxHeight = 240 });

            foreach (var result in summary.GetProperty("cases").EnumerateArray())
            {
                var unstable = result.GetProperty("unstable").GetBoolean() ? T("    不稳定", "    Unstable") : "";
                content.Children.Add(new TextBlock
                {
                    Text = $"{result.GetProperty("case")}    ·    {result.GetProperty("status")}{unstable}" +
                        $"    /    {T("尝试次数", "Attempts")} {result.GetProperty("attempts")}",
                    Classes = { "label" }
                });
                content.Children.Add(new SelectableTextBlock
                {
                    Text = result.GetProperty("detail").GetString(),
                    TextWrapping = TextWrapping.Wrap
                });
            }
            if (summary.GetProperty("results").GetArrayLength() > 0)
                content.Children.Add(new TextBlock { Text = T("尝试记录", "Attempts"), Classes = { "section" } });
            foreach (var attempt in summary.GetProperty("results").EnumerateArray())
                content.Children.Add(new SelectableTextBlock
                {
                    Text = $"{attempt.GetProperty("case")}    #{attempt.GetProperty("attempt")}    {attempt.GetProperty("status")}    {attempt.GetProperty("node")}    {attempt.GetProperty("run_id")}",
                    Classes = { "mono" },
                    TextWrapping = TextWrapping.Wrap
                });
            var dialog = new ContentDialog
            {
                Title = $"{T("测试报告", "Test report")}   ·   {job?.Status ?? batch!.Status}",
                Content = new ScrollViewer { Content = content, MaxHeight = Bounds.Height * 0.58 },
                PrimaryButtonText = T("打开报告目录", "Open folder"),
                SecondaryButtonText = (job?.Status ?? batch?.Status) == "PASS" && !_model.Busy ? T("复核证据", "Verify evidence") : "",
                CloseButtonText = T("关闭", "Close")
            };
            var action = await dialog.ShowAsync(this);
            if (action == ContentDialogResult.Primary) OpenPath(dir);
            if (action == ContentDialogResult.Secondary && batch != null)
                await RunAsync(async () =>
                {
                    var count = await Task.Run(() => SessionManifest.ReplayBatch(JobStore.Read(_host.DataDir), batch.Id));
                    Success(T($"已复核 {count} 项用例", $"Verified {count} cases"));
                });
            if (action == ContentDialogResult.Secondary && job != null)
                await RunAsync(async () =>
                {
                    var verified = await Task.Run(() => SessionManifest.Replay(JobStore.Read(_host.DataDir)
                        .Single(j => j.View.Id == job.Id && j.Project != "")));
                    Success(T("已复核会话 ", "Verified session ") + verified.Task.RunId);
                });
        }
        catch (Exception ex) { Error(ex); }
        finally { _dialogOpen = false; }
    }

    private static Bitmap? LoadFrame(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            return file.Length <= 4 * 1024 * 1024 ? Bitmap.DecodeToWidth(file, 480) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
