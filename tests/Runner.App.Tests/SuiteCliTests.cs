using System.Text.Json;
using Runner.Controller;
using Runner.Core;
using Runner.Services.Suites;
using Runner.Storage;
using Xunit;

namespace Runner.App.Tests;

public sealed partial class DesktopTests
{
    [Fact]
    public async Task FileHandoffPreviewsWithoutSideEffectsAndReturnsOnlyTheFinalSnapshot()
    {
        string data = Path.Combine(root.FullName, "store");
        string path = Path.Combine(root.FullName, "test plan.json");
        var template = await Cli(data, "template", "--output", path);
        Assert.Equal(0, template.ExitCode);
        Assert.Equal("smoke", Assert.Single(SuitePlan.Parse(File.ReadAllText(path)).Tasks).Id);
        Assert.Equal("object", (await Cli(data, "template", "--schema")).Body.GetProperty("type").GetString());
        File.WriteAllText(path, """
            {"version":1,"name":"交接","tasks":[
              {"id":"client","kind":"check","mode":"full","cases":["boot","gif"]},
              {"id":"net","kind":"check","mode":"full","cases":["N02"]},
              {"id":"docs","kind":"check","mode":"fast","changedPaths":["README.md"]}
            ]}
            """);
        var preview = await Cli(data, "run", "--plan", path, "--preview");
        Assert.Equal(0, preview.ExitCode);
        Assert.Equal(new[] { "S01", "S02", "N01", "N02" },
            preview.Body.GetProperty("tasks")[1].GetProperty("items").EnumerateArray().Select(i => i.GetString()));
        Assert.False(Directory.Exists(data));

        string unrelated;
        using (var store = new JobStore(data))
            unrelated = new BootQueue(data, store).Enqueue(root.FullName).View.Id;

        // Empty project fails preparation without launching any JVM. Both batches must still drain.
        var output = await Cli(data, "run", "--plan", path, "--project", root.CreateSubdirectory("project").FullName);
        Assert.Equal(1, output.ExitCode);
        var run = output.Body.GetProperty("runId").GetString()!;
        var result = SuiteResult.Read(data, run);
        Assert.Equal("BLOCKED", result.Status);
        Assert.Equal(6, result.Counts["BLOCKED"]);
        Assert.Equal(new[] { "client", "net", "docs" }, result.Tasks.Select(t => t.Id));
        Assert.Equal("NO_CHANGES", result.Tasks[2].Status);
        Assert.Equal(2, result.Tasks.Where(t => t.BatchId != null).Select(t => t.BatchId).Distinct().Count());
        Assert.All(result.Tasks.Take(2), t => Assert.True(File.Exists(t.ReportPath)));
        var history = JobStore.Read(data);
        Assert.Equal("PREPARING", history.Single(j => j.View.Id == unrelated).View.Status);
        Assert.All(history.Where(j => j.View.Id != unrelated), j => Assert.True(j.View.Finished));
        Assert.False(Directory.Exists(Path.Combine(data, "instances")));
        Assert.Equal(Protocol.Hash(File.ReadAllBytes(path)), result.PlanSha256);
        Assert.Equal(File.ReadAllBytes(path), File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(result.ResultPath)!, "plan.json")));
        File.Delete(path);
        var saved = await Cli(data, "result", "--run", run);
        Assert.Equal(output.ExitCode, saved.ExitCode);
        Assert.True(JsonElement.DeepEquals(output.Body, saved.Body));
        Assert.True(JsonElement.DeepEquals(output.Body, JsonElement.Parse(File.ReadAllBytes(result.ResultPath))));
    }

    [Fact]
    public async Task EmptyChangeSetNeedsNoProjectAndNoJobs()
    {
        string data = Path.Combine(root.FullName, "store");
        string path = Path.Combine(root.FullName, "plan.json");
        File.WriteAllText(path, """
            {"version":1,"name":"docs","tasks":[{"id":"docs","kind":"check","mode":"fast","changedPaths":[]}]}
            """);
        var output = await Cli(data, "run", "--plan", path);
        Assert.Equal(0, output.ExitCode);
        Assert.Equal("NO_CHANGES", output.Body.GetProperty("status").GetString());
        Assert.Empty(JobStore.Read(data));
    }
}
