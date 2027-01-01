using Runner.Reporting;

namespace Runner.Tests;

public sealed class ReportPlanTests
{
    [Fact]
    public void FullGroupsOnlyCompatibleForgeSessions()
    {
        var plan = Reports.Plan("full", []);
        Assert.Equal("forge-1.20", plan.Target);
        Assert.Equal("1.20.1", plan.RuntimeMc);
        Assert.Equal("47.4.32", plan.LoaderVersion);
        Assert.Equal(17, plan.Java);
        Assert.Equal(36, plan.Cases.Length);
        Assert.Equal(plan.Cases, plan.Sessions.SelectMany(g => g.Cases));
        Assert.Empty(plan.Unimplemented);
        Assert.Equal(new[]
        {
            "boot world chat commands", "media gif", "parse", "confirm", "layout", "drop",
            "paste-text", "paste-image", "draft", "attachment", "multi", "cancel", "history",
            "settings", "reload", "recovery", "rejoin", "S01 S02", "N01 N02 N03 N04 N05 N06",
            "R01", "R02", "R03", "R04", "R05", "R06", "R07"
        }, plan.Sessions.Select(g => string.Join(" ", g.Cases)));
        Assert.All(plan.Sessions.Where(g => g.Layer == "L4"), g =>
        {
            Assert.Equal("S02", g.Requires);
            Assert.Equal(2, g.GraphicsSlots);
            Assert.Equal(1, g.ServerSlots);
        });
    }

    [Fact]
    public void ReleaseIsolatesClientsAndPreservesStatefulServerGroups()
    {
        var release = Reports.Plan("release", []);
        Assert.Equal(38, release.Cases.Length);
        Assert.Empty(release.Unimplemented);
        Assert.Equal(new[] { "preview", "R08" }, release.Exempt);
        Assert.Equal(Reports.Plan("full", []).Cases, release.Sessions.SelectMany(s => s.Cases));
        Assert.Equal(30, release.Sessions.Count);
        Assert.All(release.Sessions.Take(21), g => Assert.Single(g.Cases));
        Assert.Equal(new[] { "S01", "S02" }, release.Sessions[21].Cases);
        Assert.Equal(6, release.Sessions[22].Cases.Count);
        Assert.Equal("R01", Assert.Single(release.Sessions[23].Cases));
    }

    [Theory]
    [InlineData("fast")]
    [InlineData("full")]
    [InlineData("release")]
    public void ExplicitCasesOverrideAutomaticSelectionAndExpandOnlyTheirDependencies(string mode)
    {
        var plan = Reports.Plan(mode, ["N03", "chat", "N02", "N03", "R01"], ["version.txt"]);
        Assert.Equal(new[] { "chat", "S01", "S02", "N01", "N02", "N03", "R01" }, plan.Cases);
        Assert.Equal(new[] { "S01", "S02", "R01" }, Reports.Plan(mode, ["R01"]).Cases);
        Assert.Equal(new[] { "S01" }, Reports.Plan(mode, ["S01"]).Cases);
        Assert.Equal(new[] { "S01", "S02" }, Reports.Plan(mode, ["S02"]).Cases);
        Assert.Equal(new[] { "gif" }, Reports.Plan(mode, ["gif"]).Cases);
    }

    [Fact]
    public void FastWithNoDiffInputUsesBootButAnEmptyDiffIsNoChanges()
    {
        Assert.Equal(new[] { "boot" }, Reports.Plan("fast", []).Cases);
        Assert.True(Reports.Plan("fast", [], []).NoChanges);
        Assert.Empty(Reports.Plan("fast", [], ["README.md", "fabric/origin/build.gradle",
            "forge/forge-1.20/src/main/java/network/Old.java", "tests/.local/reports/result.json"]).Sessions);
        Assert.Equal("history", Assert.Single(Reports.Plan("fast", ["history"], []).Cases));
    }

    [Fact]
    public void FastCombinesRelevantPathsInCatalogueOrder()
    {
        const string language = "origin/src/main/resources/assets/chatimage/lang/zh_cn.json";
        const string gif = @"forge\origin\src\main\java\widget\GifSlider.java";
        Assert.Equal(new[] { "boot", "chat", "media", "gif" },
            Reports.Plan("fast", [], [gif, language, language]).Cases);
        var protocol = Reports.Plan("fast", [], ["origin/src/main/java/network/PacketBytes.java"]);
        Assert.Equal(new[] { "world", "chat", "draft", "attachment", "multi", "cancel", "history", "rejoin" },
            protocol.Entries.Where(c => c.Layer == "L2").Select(c => c.Case));
        Assert.Equal(15, protocol.Entries.Count(c => c.Layer != "L2"));
        Assert.Equal(Reports.Plan("full", []).Cases, Reports.Plan("fast", [], ["origin/src/NewClass.java"]).Cases);
    }

    [Fact]
    public void PlanRejectsUnknownSelectionsAndDoesNotShareMutableCaseArrays()
    {
        Assert.Throws<ArgumentException>(() => Reports.Plan("unknown", ["boot"]));
        Assert.Throws<ArgumentException>(() => Reports.Plan("full", ["boot", "R08"]));
        var requested = new[] { "boot" };
        var plan = Reports.Plan("fast", requested);
        requested[0] = "chat";
        plan.Cases[0] = "world";
        Assert.Equal("boot", Assert.Single(plan.Cases));
    }
}
