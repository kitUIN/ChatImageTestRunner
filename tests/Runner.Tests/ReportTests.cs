using System.Text.Json;
using Runner.Reporting;

namespace Runner.Tests;

public sealed class ReportTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("RunnerReport-");
    private string Output => Path.Combine(_folder.FullName, "report");
    private string Markdown => File.ReadAllText(Path.Combine(Output, "report.md"));
    private static readonly TestPlan Boot = Reports.Plan("fast", ["boot"]);

    private static Observation Row(string status, int attempt = 1, string id = "boot") =>
        new(id, status, attempt, "", $"session-{attempt}", "local");

    private JsonElement Write(int expectedExitCode, TestPlan plan, params Observation[] results)
    {
        Assert.Equal(expectedExitCode, Reports.Write(Output, plan, results));
        var json = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Path.Combine(Output, "report.json")));
        Assert.Equal(expectedExitCode, json.GetProperty("exit_code").GetInt32());
        Assert.Contains("ChatImage 测试报告", Markdown);
        return json;
    }

    [Fact]
    public void StrictReleaseCannotPassOnTheSupportedSubsetOrAcceptAnExemptionFromAWorker()
    {
        var release = Reports.Plan("release", []);
        var rows = Reports.Plan("full", []).Cases.Select(name => Row("PASS", id: name)).ToArray();
        var result = Write(1, release, rows.Where(r => r.Case != "R07").ToArray());
        var counts = result.GetProperty("counts");
        Assert.Equal(35, counts.GetProperty("PASS").GetInt32());
        Assert.Equal(1, counts.GetProperty("NOT_RUN").GetInt32());
        Assert.Equal(2, counts.GetProperty("N/A").GetInt32());
        Assert.Empty(result.GetProperty("errors").EnumerateArray());
        Assert.Contains("未收到必测结果", Markdown);
        Write(0, release, rows);
        var forged = Write(1, release, [.. rows, Row("PASS", id: "preview")]);
        Assert.NotEmpty(forged.GetProperty("errors").EnumerateArray());
    }

    [Fact]
    public void PassedBootIsSuccessfulOnlyWithinTheSelectedScope()
    {
        var json = Write(0, Boot, Row("PASS"));
        Assert.True(json.GetProperty("selected_passed").GetBoolean());
        Assert.Equal(1, json.GetProperty("expected").GetInt32());
        Assert.Equal(1, json.GetProperty("by").GetProperty("layer").GetProperty("L2").GetProperty("PASS").GetInt32());
        Assert.Contains("仅覆盖本次选定的用例", Markdown);
    }

    [Fact]
    public void FullKeepsUnobservedCasesVisibleAndDistinguishesMissingFromNotRun()
    {
        var json = Write(1, Reports.Plan("full", []), Row("PASS"), Row("NOT_RUN", id: "world"));
        Assert.Equal(36, json.GetProperty("expected").GetInt32());
        Assert.Equal(2, json.GetProperty("attempts").GetInt32());
        Assert.Equal(34, json.GetProperty("incomplete").GetInt32());
        Assert.Equal(35, json.GetProperty("counts").GetProperty("NOT_RUN").GetInt32());
        Assert.False(json.GetProperty("selected_passed").GetBoolean());
        Assert.Contains("未收到必测结果", Markdown);
        Assert.Contains("R01", Markdown);
        Assert.Equal("boot", Write(1, Boot).GetProperty("missing")[0].GetString());
    }

    [Fact]
    public void FailuresSurviveOutOfOrderRetries()
    {
        var json = Write(1, Boot, Row("PASS", 3), Row("FAIL"), Row("BLOCKED", 2));
        Assert.Equal(3, json.GetProperty("attempts").GetInt32());
        Assert.Equal(1, json.GetProperty("counts").GetProperty("FAIL").GetInt32());
        Assert.Equal("boot", json.GetProperty("unstable")[0].GetString());
        var results = json.GetProperty("results");
        Assert.Equal(new[] { 1, 2, 3 }, results.EnumerateArray().Select(row => row.GetProperty("attempt").GetInt32()));
        Assert.Contains("重试通过，保留先前失败结论", Markdown);
    }

    [Fact]
    public void RepeatedAttemptsCannotInflateCoverageOrPassValidation()
    {
        var json = Write(1, Boot, Row("PASS"), Row("PASS"));
        Assert.Equal(1, json.GetProperty("attempts").GetInt32());
        Assert.Equal(1, json.GetProperty("counts").GetProperty("PASS").GetInt32());
        Assert.Contains("重复提交", Markdown);
    }

    [Fact]
    public void MostRecentAttemptWinsInTheAbsenceOfFailure()
    {
        var json = Write(0, Boot, Row("PASS", 2), Row("BLOCKED"));
        Assert.Empty(json.GetProperty("unstable").EnumerateArray());
        Write(1, Boot, Row("BLOCKED", 2), Row("PASS"));
        var failed = Write(1, Boot, Row("FAIL"), Row("PASS", 2), Row("NOT_RUN", 3));
        Assert.Empty(failed.GetProperty("unstable").EnumerateArray());
        Assert.Equal(1, failed.GetProperty("counts").GetProperty("FAIL").GetInt32());
    }

    [Theory]
    [InlineData("FAIL")]
    [InlineData("NOT_RUN")]
    [InlineData("BLOCKED")]
    [InlineData("N/A")]
    [InlineData("NO_STABLE")]
    public void RequiredCasesCannotBeSkippedOrSelfExempted(string status)
    {
        var json = Write(1, Reports.Plan("release", ["boot", "world"]), Row("PASS"), Row(status, id: "world"));
        Assert.Equal(1, json.GetProperty("counts").GetProperty(status).GetInt32());
        Assert.False(json.GetProperty("selected_passed").GetBoolean());
    }

    [Fact]
    public void BadResultsNeverProduceAGreenReport()
    {
        foreach (var invalid in new[] { Row("PASS", 0), Row("UNKNOWN", 2), Row("PASS", id: "world"),
                     Row("FAIL"), Row("PASS", 2) with { RunId = "" } })
        {
            var json = Write(1, Boot, Row("PASS"), invalid);
            Assert.NotEmpty(json.GetProperty("errors").EnumerateArray());
            Assert.False(json.GetProperty("selected_passed").GetBoolean());
        }
    }

    [Fact]
    public void NetworkRequiresServerRestartAndConsistentStepsWithinEachAttempt()
    {
        var plan = Reports.Plan("full", ["N02"]);
        var start = Row("PASS", id: "S01");
        var restart = Row("PASS", id: "S02");
        var join = Row("PASS", 2, "N01") with { Node = "worker-A" };
        var send = Row("PASS", 2, "N02") with { Node = "worker-A" };
        Write(0, plan, send, join, restart, start);
        Write(1, plan, start, restart with { RunId = "another" }, join, send);
        Write(1, plan, start, restart, join, send with { Node = "worker-B" });
        Write(1, plan, start, restart, join, send with { Attempt = 3 });
        Write(1, plan, start, restart, join, send, Row("PASS", 2, "S01"));
        var json = Write(1, plan, start, restart with { Status = "BLOCKED" }, join, send);
        Assert.Equal(2, json.GetProperty("counts").GetProperty("FAIL").GetInt32());
    }

    [Fact]
    public void GroupedClientsShareAnAnchorButReleaseUsesIsolatedRuns()
    {
        var full = Reports.Plan("full", ["boot", "world"]);
        var world = Row("PASS", id: "world") with { RunId = "isolated" };
        Write(1, full, Row("PASS"), world);
        Write(0, Reports.Plan("release", full.Cases), Row("PASS"), world);
        var recovery = Write(1, full, Row("FAIL"), world);
        Assert.Equal(1, recovery.GetProperty("counts").GetProperty("PASS").GetInt32());
    }

    [Fact]
    public void EmptyFastDiffIsASkipAndNeverClaimsSuccessForAnyCase()
    {
        var json = Write(0, Reports.Plan("fast", [], []));
        Assert.False(json.GetProperty("selected_passed").GetBoolean());
        Assert.Contains("NO_CHANGES", Markdown);
    }

    [Fact]
    public void BothExportsRedactFreeTextAndKeepOnlySafeDiagnosticsAndSessionIdentifiers()
    {
        const string session = "20261229-120000-1234abcd";
        var first = Row("FAIL") with
        {
            Detail = "Authorization: Bearer PRIVATE_KEY\n[CHAT] <User> 私聊正文 /home/user/secrets",
            Node = @"C:\Users\Alice\secret", RunId = "session | PRIVATE_RUN"
        };
        var second = first with { Attempt = 2, RunId = session, Detail = "缺少主菜单帧或文件过大" };
        var json = Write(1, Boot, first, second);
        foreach (var output in new[] { json.GetRawText(), Markdown })
        {
            foreach (var value in new[] { "PRIVATE_KEY", "私聊正文", "/home/user", "Alice", "PRIVATE_RUN" })
                Assert.DoesNotContain(value, output);
            Assert.Contains(session, output);
            Assert.Contains(second.Detail, output);
            Assert.Contains("node-1", output);
        }
    }

    public void Dispose() => _folder.Delete(recursive: true);
}
