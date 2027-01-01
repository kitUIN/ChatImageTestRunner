using System.Diagnostics;
using System.Text.Json;
using Runner.Core;
using Runner.Services.Suites;
using Runner.Storage;
using Xunit;

namespace Runner.App.Tests;

public sealed partial class DesktopTests
{
    [Fact]
    public async Task BaselinePreviewIsReadOnlyAndRejectsMixedPlansBeforeSetup()
    {
        string data = Path.Combine(root.FullName, "data");
        string plan = Path.Combine(root.FullName, "check.json");
        File.WriteAllText(plan, """
            {"version":1,"name":"小范围","tasks":[{"id":"basic","kind":"check","mode":"full","cases":["chat","N01"]}]}
            """);
        var preview = await Cli(data, "baseline", "--plan", plan, "--preview");
        Assert.Equal(0, preview.ExitCode);
        var task = preview.Body.GetProperty("tasks")[0];
        Assert.Equal(3, task.GetProperty("sessions").GetInt32());
        Assert.Equal(new[] { "chat", "S01", "S02", "N01" }, task.GetProperty("items").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(2, (await Cli(data, "baseline", "--plan", plan)).ExitCode);
        Assert.Equal(2, (await Cli(data, "baseline", "--plan", plan, "--allow-server")).ExitCode);
        Assert.Equal(2, (await Cli(data, "baseline", "--plan", plan, "--build")).ExitCode);
        File.WriteAllText(plan, """
            {"version":1,"name":"拒绝","tasks":[{"id":"early","kind":"check","mode":"fast"},{"id":"other","kind":"matrix"}]}
            """);
        Assert.Equal(2, (await Cli(data, "baseline", "--plan", plan, "--preview")).ExitCode);
        Assert.False(Directory.Exists(data));
    }

    [Fact]
    public async Task BaselineWorkConservingRequiresLocalAndPreferredNodeAndIsOptIn()
    {
        string data = Path.Combine(root.FullName, "data");
        string[] profile = ["baseline-config", "--project", root.FullName, "--listen", "https://127.0.0.1:0",
            "--prefer-node", Guid.NewGuid().ToString("N"), "--publisher-dir", root.FullName];
        Assert.Equal(2, (await Cli(data, "baseline-config", "--project", root.FullName, "--work-conserving")).ExitCode);
        Assert.Equal(2, (await Cli(data, [.. profile, "--work-conserving", "--no-local"])).ExitCode);
        Assert.Equal(2, (await Cli(data, "baseline", "--work-conserving")).ExitCode);
        Assert.False(File.Exists(Path.Combine(data, "baseline.json")));
        Assert.Equal(0, (await Cli(data, profile)).ExitCode);
        Assert.False(SavedMode());
        Assert.Equal(0, (await Cli(data, [.. profile, "--work-conserving"])).ExitCode);
        Assert.True(SavedMode());

        bool SavedMode() => JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(data, "baseline.json")))
            .GetProperty("workConserving").GetBoolean();
    }

    [Fact]
    public async Task RevokedProjectConsentProducesATerminalReportWithoutStartingAJob()
    {
        string data = Path.Combine(root.FullName, "store");
        string project = root.CreateSubdirectory("empty").FullName;
        string plan = Path.Combine(root.FullName, "server.json");
        File.WriteAllText(plan, """
            {"version":1,"name":"无授权","tasks":[{"id":"server","kind":"check","mode":"full","cases":["S02"]}]}
            """);
        Assert.Equal(0, (await Cli(data, "baseline-config", "--project", project, "--allow-server",
            "--consent-project", project)).ExitCode);
        var output = await Cli(data, "baseline", "--plan", plan);
        Assert.Equal(1, output.ExitCode);
        Assert.Equal("BLOCKED", output.Body.GetProperty("status").GetString());
        Assert.Equal(2, output.Body.GetProperty("counts").GetProperty("NOT_RUN").GetInt32());
        Assert.Contains("授权", output.Body.GetProperty("detail").GetString());
        Assert.Empty(JobStore.Read(data));
        Assert.False(File.Exists(Path.Combine(data, "eula.json")));
    }

    [Fact]
    public async Task DetachedBaselineFreezesPlanAndReturnsBlockedReportOnReconnect()
    {
        string data = Path.Combine(root.FullName, "data with space");
        string project = root.CreateSubdirectory("empty").FullName;
        string plan = Path.Combine(root.FullName, "plan.json");
        File.WriteAllText(plan, """
            {"version":1,"name":"验证归档","tasks":[
              {"id":"server","kind":"check","mode":"full","cases":["S02"]},
              {"id":"docs","kind":"check","mode":"fast","changedPaths":[]}]}
            """);
        var bytes = File.ReadAllBytes(plan);
        Assert.Equal(0, (await Cli(data, "baseline-config", "--project", project, "--timeout", "30")).ExitCode);
        var start = await Cli(data, "baseline", "--plan", plan, "--detach");
        Assert.Equal(0, start.ExitCode);
        Assert.Equal("SUBMITTED", start.Body.GetProperty("status").GetString());
        string id = start.Body.GetProperty("runId").GetString()!;
        File.Delete(plan);
        var saved = await Cli(data, "wait", "--run", id, "--timeout", "20");
        Assert.Equal(1, saved.ExitCode);
        var result = SuiteResult.Read(data, id);
        Assert.Equal(Protocol.Hash(bytes), result.PlanSha256);
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(SuiteResult.Folder(data, id), "plan.json")));
        Assert.Equal("BLOCKED", result.Status);
        Assert.Equal(2, result.Counts["BLOCKED"]);
        Assert.Null(result.Tasks[0].VerifiedCases);
        Assert.Equal("NO_CHANGES", result.Tasks[1].Status);
        Assert.All(JobStore.Read(data), job => Assert.True(job.View.Finished));
        foreach (string command in new[] { "wait", "cancel", "result" })
        {
            var replay = await Cli(data, command, "--run", id);
            Assert.Equal(saved.ExitCode, replay.ExitCode);
            Assert.True(JsonElement.DeepEquals(saved.Body, replay.Body));
        }
    }

    [Fact]
    public async Task BaselineReturnsOneFinalObjectWithoutRestoringOldJobs()
    {
        string data = Path.Combine(root.FullName, "data");
        using (var store = new JobStore(data))
            new Runner.Controller.BootQueue(data, store).Enqueue(root.FullName);
        string plan = Path.Combine(root.FullName, "plan.json");
        File.WriteAllText(plan, """
            {"version":1,"name":"文档","tasks":[{"id":"doc","kind":"check","mode":"fast","changedPaths":[]}]}
            """);
        Assert.Equal(0, (await Cli(data, "baseline-config", "--project", root.FullName)).ExitCode);
        var result = await Cli(data, "baseline", "--plan", plan);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("NO_CHANGES", result.Body.GetProperty("status").GetString());
        Assert.Equal("PREPARING", Assert.Single(JobStore.Read(data)).View.Status);
        Assert.True(JsonElement.DeepEquals(result.Body, JsonElement.Parse(
            File.ReadAllBytes(result.Body.GetProperty("resultPath").GetString()!))));
    }

    [Fact]
    public async Task BaselineWaitTimeoutDoesNotCancelAndDeadSupervisorCannotReportSuccess()
    {
        string data = Path.Combine(root.FullName, "data");
        string id = Guid.NewGuid().ToString("N");
        var folder = Directory.CreateDirectory(SuiteResult.Folder(data, id)).FullName;
        using var owner = Process.GetCurrentProcess();
        string pid = Path.Combine(folder, "owner.json");
        File.WriteAllText(pid, Protocol.Encode(new { pid = owner.Id, started = owner.StartTime.ToUniversalTime().Ticks }));
        File.WriteAllText(Path.Combine(folder, "submission.json"), Protocol.Encode(new
        {
            profile = new { project = root.FullName, build = false, memory = 4096, timeout = 60,
                allowServer = false, allowNetwork = false, consentProject = (string?)null, listen = (string?)null, local = true },
            planSha256 = new string('a', 64), submittedAt = DateTimeOffset.UtcNow, name = "中断",
            tasks = new { main = new[] { "chat" } }
        }));
        var wait = await Cli(data, "wait", "--run", id, "--timeout", "1");
        Assert.Equal("WAIT_TIMEOUT", wait.Body.GetProperty("status").GetString());
        Assert.False(File.Exists(Path.Combine(folder, "cancel")));
        Assert.False(File.Exists(Path.Combine(folder, "result.json")));
        File.WriteAllText(pid, Protocol.Encode(new { pid = owner.Id, started = 0L }));
        var dead = await Cli(data, "wait", "--run", id);
        Assert.Equal(2, dead.ExitCode);
        Assert.Equal("INTERRUPTED", dead.Body.GetProperty("status").GetString());
        Assert.Equal(1, dead.Body.GetProperty("counts").GetProperty("NOT_RUN").GetInt32());
    }
}
