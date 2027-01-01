using System.Text.Json;
using Runner.Core;
using Runner.Reporting;
using Runner.Services;
using Runner.Services.Suites;

namespace Runner.Tests;

public sealed class SuitePlanTests
{
    private sealed class InlineProgress(Action<string> action) : IProgress<string>
    {
        public void Report(string line) => action(line);
    }

    [Fact]
    public async Task CancellationDrainsSubmittedBatchesAndMarksEveryRemainingTask()
    {
        var root = Directory.CreateTempSubdirectory("RunnerCancelSuite-");
        try
        {
            var project = root.CreateSubdirectory("emptyProject").FullName;
            string file = Path.Combine(root.FullName, "plan.json");
            File.WriteAllText(file, """
                {"version":1,"name":"取消","tasks":[
                  {"id":"one","kind":"check","mode":"full","cases":["boot","gif"]},
                  {"id":"two","kind":"check","mode":"full","cases":["S02"]}
                ]}
                """);
            var suite = SuiteRun.Load(file, new(Project: project), default);
            string data = Path.Combine(root.FullName, "store");
            await using var host = new RunnerHost(data, localEnabled: false, deferController: true);
            using var stop = new CancellationTokenSource();
            var result = await suite.RunAsync(host, stop.Token, new InlineProgress(line =>
            {
                if (!line.StartsWith("one  Batch ")) return;
                Assert.Empty(Directory.GetFiles(data, "result.json", SearchOption.AllDirectories));
                stop.Cancel();
            }));
            Assert.Equal("CANCELLED", result.Status);
            Assert.Equal(130, result.ExitCode);
            Assert.True(Assert.Single(host.Batches).Finished);
            Assert.All(host.Jobs, j => Assert.True(j.Finished));
            Assert.Equal("NOT_RUN", result.Tasks[1].Status);
            Assert.Equal(new[] { "S01", "S02" }, result.Tasks[1].Items.Select(i => i.Id));
            Assert.Equal(4, result.Counts.Values.Sum());
            Assert.Equal(result.ExitCode, SuiteResult.Read(data, result.RunId).ExitCode);
            Assert.Throws<ArgumentException>(() => SuiteResult.Read(data, "../bad"));
            Assert.Throws<FileNotFoundException>(() => SuiteResult.Read(data, Guid.NewGuid().ToString("N")));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void GeneratedTemplateRunsOnlyBootAndSchemaOffersCurrentCatalogue()
    {
        var example = SuitePlan.Parse(SuitePlan.Template);
        Assert.Equal(1, example.Version);
        var smoke = Assert.Single(example.Tasks);
        Assert.Equal("check", smoke.Kind);
        Assert.Equal("fast", smoke.Mode);
        Assert.Equal("boot", Assert.Single(smoke.Cases!));
        var kinds = JsonElement.Parse(SuitePlan.Schema).GetProperty("properties").GetProperty("tasks")
            .GetProperty("items").GetProperty("oneOf").EnumerateArray()
            .Select(variant => variant.GetProperty("properties"))
            .ToDictionary(properties => properties.GetProperty("kind").GetProperty("const").GetString()!);
        Assert.Equal(new[] { "check", "compat", "inspect", "matrix" }, kinds.Keys.Order());
        Assert.Equal(Reports.Plan("full", []).Cases, kinds["check"].GetProperty("cases").GetProperty("items")
            .GetProperty("enum").EnumerateArray().Select(c => c.GetString()));
    }

    [Fact]
    public void RoundTripPreservesOmittedSelectionsAndEmptyChangeSets()
    {
        var plan = SuitePlan.Parse("""
            {"version":1,"name":"发布回归","tasks":[
              {"id":"release","kind":"check","mode":"release"},
              {"id":"diff","kind":"check","mode":"fast","changedPaths":[]},
              {"id":"files","kind":"check","mode":"fast","changedPaths":["./origin/A.java","tests\\mc_smoke.py"]},
              {"id":"servers","kind":"compat","ids":["V09","P11"]},
              {"id":"all","kind":"compat"},
              {"id":"jars","kind":"inspect","targets":["forge-1.20","fabric-26.1.2","bukkit-1.16.5"]},
              {"id":"all-jars","kind":"inspect"}
            ]}
            """);
        var copy = SuitePlan.Parse(Protocol.Encode(plan));
        Assert.Equal("发布回归", copy.Name);
        Assert.Null(copy.Tasks[0].Cases);
        Assert.Empty(copy.Tasks[1].ChangedPaths!);
        Assert.Equal(new[] { "./origin/A.java", @"tests\mc_smoke.py" }, copy.Tasks[2].ChangedPaths);
        Assert.Equal(new[] { "V09", "P11" }, copy.Tasks[3].Ids);
        Assert.Null(copy.Tasks[4].Ids);
        Assert.Equal(new[] { "forge-1.20", "fabric-26.1.2", "bukkit-1.16.5" }, copy.Tasks[5].Targets);
        Assert.Null(copy.Tasks[6].Targets);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("""{"version":2,"name":"x","tasks":[{"id":"a","kind":"inspect"}]}""")]
    [InlineData("""{"version":"1","name":"x","tasks":[{"id":"a","kind":"inspect"}]}""")]
    [InlineData("""{"version":1,"version":1,"name":"x","tasks":[{"id":"a","kind":"inspect"}]}""")]
    [InlineData("""{"version":1,"name":" ","tasks":[{"id":"a","kind":"inspect"}]}""")]
    [InlineData("""{"version":1,"name":"x","tasks":[]}""")]
    [InlineData("""{"version":1,"name":"x","allowServer":true,"tasks":[{"id":"a","kind":"inspect"}]}""")]
    [InlineData("""{"version":1,"name":"x","tasks":[{"id":"one","kind":"inspect"},{"id":"ONE","kind":"compat"}]}""")]
    public void RejectInvalidPlans(string json) => Assert.Throws<InvalidDataException>(() => SuitePlan.Parse(json));

    [Theory]
    [InlineData("null")]
    [InlineData("""{"id":"a","kind":"check"}""")]
    [InlineData("""{"id":"a","kind":"check","mode":"quick"}""")]
    [InlineData("""{"id":"a","kind":"check","mode":"fast","cases":null}""")]
    [InlineData("""{"id":"a","kind":"check","mode":"release","cases":[]}""")]
    [InlineData("""{"id":"a","kind":"check","mode":"full","cases":["boot","boot"]}""")]
    [InlineData("""{"id":"a","kind":"check","mode":"full","cases":["R08"]}""")]
    [InlineData("""{"id":"a","kind":"check","mode":"fast","cases":["boot"],"changedPaths":[]}""")]
    [InlineData("""{"id":"a","kind":"check","mode":"full","changedPaths":[]}""")]
    [InlineData("""{"id":"a","kind":"check","mode":"fast","changedPaths":["src/../file"]}""")]
    [InlineData("""{"id":"a","kind":"check","mode":"fast","changedPaths":["D:\\repo\\file"]}""")]
    [InlineData("""{"id":"a","kind":"check","mode":"fast","changedPaths":["/file"]}""")]
    [InlineData("""{"id":"a","kind":"check","mode":"fast","changedPaths":[null]}""")]
    [InlineData("""{"id":"a","kind":"compat","ids":[]}""")]
    [InlineData("""{"id":"a","kind":"compat","ids":["V01,V02"]}""")]
    [InlineData("""{"id":"a","kind":"compat","ids":["V01","V01"]}""")]
    [InlineData("""{"id":"a","kind":"compat","ids":[12]}""")]
    [InlineData("""{"id":"a","kind":"compat","targets":null}""")]
    [InlineData("""{"id":"a","kind":"matrix","ids":[]}""")]
    [InlineData("""{"id":"a","kind":"matrix","drivers":"untrusted"}""")]
    [InlineData("""{"id":"a","kind":"inspect","targets":[]}""")]
    [InlineData("""{"id":"a","kind":"inspect","targets":["forge-1.20\n"]}""")]
    [InlineData("""{"id":"a","kind":"inspect","targets":["fabric-*"]}""")]
    [InlineData("""{"id":"a","kind":"inspect","manifest":"untrusted"}""")]
    [InlineData("""{"id":"../a","kind":"inspect"}""")]
    [InlineData("""{"id":"a","kind":"run"}""")]
    public void InvalidTaskReportsItsPosition(string task)
    {
        string json = $$$"""{"version":1,"name":"x","tasks":[{"id":"first","kind":"inspect"},{{{task}}}]}""";
        var error = Assert.Throws<InvalidDataException>(() => SuitePlan.Parse(json));
        Assert.Contains("tasks[1]", error.Message);
    }
}
