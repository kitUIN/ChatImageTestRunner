using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.VisualTree;
using FluentAvalonia.UI.Controls;
using Runner.Controller;
using Runner.Core;
using Runner.Reporting;
using Runner.Services;
using Runner.Storage;
using Xunit;

namespace Runner.App.Tests;

public sealed partial class DesktopTests
{
    private sealed record Output(int ExitCode, JsonElement Body);

    private async Task<Output> Cli(string dataDir, params string[] args)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = root.FullName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8,
            StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Runner.Cli.dll"));
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("--data-dir");
        start.ArgumentList.Add(dataDir);
        using var child = Process.Start(start)!;
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        try { await child.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            throw;
        }
        var json = await output;
        Assert.False(string.IsNullOrWhiteSpace(json), await errors);
        return new(child.ExitCode, JsonSerializer.Deserialize<JsonElement>(json));
    }

    private static void CompareReport(BatchView batch, Output cli, string[] selected, string markdown, string json)
    {
        Assert.True(batch.Finished);
        Assert.Equal("BLOCKED", batch.Status);
        Assert.True(cli.Body.GetProperty("finished").GetBoolean());
        Assert.Equal(batch.Status, cli.Body.GetProperty("status").GetString());
        Assert.Equal(batch.Mode, cli.Body.GetProperty("mode").GetString());
        Assert.Equal(batch.Summary, cli.Body.GetProperty("summary").GetString());
        var report = cli.Body.GetProperty("reportPath").GetString()!;
        Assert.Equal(markdown, File.ReadAllText(report));
        var desktop = JsonSerializer.Deserialize<JsonElement>(json);
        var console = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.ChangeExtension(report, ".json")));
        Assert.True(JsonElement.DeepEquals(desktop, console), $"Different reports for {batch.Mode}");
        Assert.Equal(1, cli.ExitCode);
        Assert.Equal(cli.ExitCode, desktop.GetProperty("exit_code").GetInt32());
        Assert.Equal(selected.Length, desktop.GetProperty("expected").GetInt32());
        var exempt = selected.Count(name => name is "preview" or "R08");
        Assert.Equal(selected.Length - exempt, desktop.GetProperty("counts").GetProperty("BLOCKED").GetInt32());
        if (exempt > 0) Assert.Equal(exempt, desktop.GetProperty("counts").GetProperty("N/A").GetInt32());
        Assert.Equal(selected, desktop.GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("case").GetString()));
    }

    // Exercise the live controls, report dialog and a separate CLI process with two distinct stores.
    private async Task ComparePlanAndRun(MainWindow window, Dashboard ui, string mode, string[] cases)
    {
        var project = root.CreateSubdirectory("empty project").FullName;
        var data = Path.Combine(root.FullName, "cli-" + mode);
        ui.Project = project;
        window.Navigation.SelectedItem = window.PlanItem;
        window.Plan.Mode.SelectedIndex = mode switch { "fast" => 0, "full" => 1, _ => 2 };
        window.Plan.Selection.SelectedIndex = cases.Length > 0 ? 1 : 0;
        foreach (var choice in window.Plan.Choices.Children.OfType<CheckBox>())
            choice.IsChecked = cases.Contains(choice.Content?.ToString());
        var prior = ui.Batches.Select(b => b.Batch.Id).ToHashSet();
        Click(window.Plan.PreviewButton);
        var planned = window.Plan.ReadPlan();
        string[] selection = cases.Length > 0 ? ["--cases", string.Join(',', cases)] : [];
        var preview = await Cli(data, ["plan", "--mode", mode, .. selection]);
        Assert.Equal(0, preview.ExitCode);
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(planned, JsonSerializerOptions.Web), preview.Body));
        Assert.Equal(cases.Length > 0 ? cases.Length : mode == "release" ? 38 : 36, planned.Cases.Length);
        Assert.False(Directory.Exists(data));
        Assert.Equal(prior.Count, ui.Batches.Count);

        Click(window.Plan.RunButton);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        BatchRow? row;
        while ((row = ui.Batches.SingleOrDefault(b => !prior.Contains(b.Batch.Id) && b.Batch.Finished)) == null)
            await Task.Delay(40, timeout.Token);
        // Wait for the UI dispatcher to publish both observable collections.
        var id = row.Batch.Id;
        JobRow[] jobs;
        while ((jobs = ui.Jobs.Where(j => j.Job.BatchId == id).ToArray()).Length != planned.Sessions.Count ||
               jobs.Any(j => !j.Job.Finished))
            await Task.Delay(40, timeout.Token);
        Assert.All(jobs, j => Assert.Equal("BLOCKED", j.Job.Status));
        var result = await Cli(data, ["check", "--project", project, "--mode", mode, "--no-local", "--timeout", "15", .. selection]);
        Assert.NotEqual(row.Batch.ReportPath, result.Body.GetProperty("reportPath").GetString());
        CompareReport(row.Batch, result, planned.Cases, File.ReadAllText(row.Batch.ReportPath),
            File.ReadAllText(Path.ChangeExtension(row.Batch.ReportPath, ".json")));
        Assert.False(Directory.Exists(Path.Combine(data, "instances")));

        window.Navigation.SelectedItem = window.ReportsItem;
        Button? open;
        while ((open = window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
            b.IsEffectivelyVisible && b.DataContext is BatchRow entry && entry.Batch.Id == row.Batch.Id &&
            b.Content?.ToString() == "报告")) == null) await Task.Delay(40, timeout.Token);
        Click(open);
        ContentDialog? VisibleDialog() => window.GetVisualDescendants().OfType<ContentDialog>()
            .SingleOrDefault(d => d.IsEffectivelyVisible);
        ContentDialog? dialog;
        while ((dialog = VisibleDialog()) == null) await Task.Delay(40, timeout.Token);
        Assert.Contains(row.Batch.Status, dialog.Title?.ToString());
        var panel = Assert.IsType<StackPanel>(Assert.IsType<ScrollViewer>(dialog.Content).Content);
        var text = panel.Children.OfType<TextBlock>().Select(t => t.Text ?? "").ToArray();
        Assert.Contains(text, line => line.Contains($"退出码 {result.ExitCode}"));
        foreach (var testCase in planned.Cases)
            Assert.Contains(text, line => line.StartsWith(testCase + " ", StringComparison.Ordinal) &&
                line.Contains(planned.Exempt.Contains(testCase) ? "N/A" : "BLOCKED"));
        dialog.Hide(ContentDialogResult.None);
        while (VisibleDialog() != null) await Task.Delay(40, timeout.Token);
    }

    [Fact]
    public async Task UnauthorizedServerStaysBlockedAcrossDesktopAndCliResume()
    {
        var data = root.CreateSubdirectory("no-consent").FullName;
        var eula = await Cli(data, "eula");
        Assert.Equal(0, eula.ExitCode);
        Assert.False(eula.Body.GetProperty("accepted").GetBoolean());
        var plan = Reports.Plan("release", ["S02"]);
        // Create the preflight state at the scheduler boundary without building a mod or installing a server.
        using (var store = new JobStore(data))
        {
            var queue = new BootQueue(data, store);
            var job = Assert.Single(queue.EnqueueBatch(root.FullName, plan, false));
            var runtime = new BootPlan(Protocol.SessionTarget, new string('1', 64), new(new string('2', 64), 1),
                new(new string('3', 64), 1), new string('4', 64), "S01,S02", job.View.BatchId, new string('5', 64));
            queue.Ready(job.View.Id, new(runtime, new Dictionary<string, string>()));
            var worker = new Capacity(true, true, false, 8192, 8192, runtime.RuntimeSha256, 2048,
                AllowServer: true, Eula: false, ServerLock: runtime.ServerLock, ServerSlots: 1);
            var denial = queue.Exchange("local", new Request("poll", worker));
            Assert.Null(denial.Task);
            Assert.Contains("EULA", denial.Reason);
            queue.BlockQueued(job.View.Id, denial.Reason!);
        }

        var desktop = new Dashboard { Controller = true };
        await using (var host = new RunnerHost(data, localEnabled: false, deferController: true))
        {
            Assert.False(host.EulaAccepted);
            desktop.Refresh(host, false, false);
            Assert.Contains("EULA", Assert.Single(desktop.Jobs).Step);
        }
        var batch = Assert.Single(desktop.Batches).Batch;
        var markdown = File.ReadAllText(batch.ReportPath);
        var json = File.ReadAllText(Path.ChangeExtension(batch.ReportPath, ".json"));
        var resumed = await Cli(data, "resume", "--batch", batch.Id, "--timeout", "10");
        CompareReport(batch, resumed, plan.Cases, markdown, json);
        Assert.False(File.Exists(Path.Combine(data, "eula.json")));
        Assert.False(Directory.Exists(Path.Combine(data, "instances")));
    }
}
