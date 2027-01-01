using Runner.Services.Compatibility;
using System.Text.Json;

namespace Runner.Tests;

public sealed class ManagedScopeTests : MatrixFixture
{
    [Fact]
    public void CompleteMatrixPreservesAllBranchesAndProducesImmutablePins()
    {
        var file=Path.Combine(root.FullName,"pending.json");
        var report=ManagedScope.Compare(Csv,Manifest,[],null,file,default);
        Assert.Equal(4,report.Environments);
        Assert.True(report.Counts["PLAN_BLOCKED"]>0);
        Assert.Equal(report.Pending+report.Counts["PLAN_BLOCKED"],report.Total);
        var pending=ManagedPlan.Read(file);
        Assert.Equal(report.CsvSha256,pending.CsvSha256);
        Assert.Equal(2,pending.Products!.Count);
        Assert.Equal(report.Pending,MatrixRuntime.Resolve(pending,Csv,Manifest,default).Items.Length);
        Assert.Throws<IOException>(()=>ManagedScope.Compare(Csv,Manifest,[],null,file,default));
        File.AppendAllText(Csv,"\n");
        Assert.Throws<InvalidDataException>(()=>MatrixRuntime.Resolve(pending,Csv,Manifest,default));
    }

    [Fact]
    public void AnUnboundSummaryCannotSatisfyAnyDeployment()
    {
        var path=Path.Combine(root.FullName,"coverage.json");
        File.WriteAllText(path,"""{"groups":{},"rows":{"V33":{"mc":"1.18.1","detail":{"专项":"K01 通过","专服":"通过"}}}}""");
        var report=ManagedScope.Compare(Csv,Manifest,[path],null,null,default);
        Assert.Equal(2,report.Counts["REVIEW_REQUIRED"]);
        Assert.DoesNotContain(report.Decisions,x=>x.Decision is "VERIFIED" or "HISTORICAL");
        Assert.Contains(report.Decisions,x=>x.Item.Id=="V33.K14" && x.Decision=="NOT_RUN");
    }

    [Fact]
    public void HistoryCannotConvertAServerOnlyReceiptIntoK16()
    {
        using var doc=JsonDocument.Parse("""{"key":"P03-V33","sessions":[{"case":"N05"}]}""");
        Assert.Throws<InvalidDataException>(()=>ManagedScope.CheckOriginal(doc.RootElement,"P03-V33",[new('a',64),new('b',64)]));
    }

    [Fact]
    public void LocalArchiveReaderRegression()
    {
        // Opt-in fixture only. Do not copy a user's old reports into source or CI.
        var project=Environment.GetEnvironmentVariable("RUNNER_TEST_HISTORY");
        if (project==null) return;
        var reports=Path.Combine(project,"outputs");
        var main=Path.Combine(reports,"compat-v1-20261230");
        var k16=Path.Combine(reports,"k16-dual-20261230","final-546d554b");
        var report=ManagedScope.Compare(Path.Combine(project,"docs","ChatImage-Compatibility-Plan.csv"),
            Path.Combine(project,"tests",".local","compat-fix-1230","distribution","ChatImage-2.0.0-builds.json"),
            [Path.Combine(reports,"compat-run-20261229-2125","coverage.json"),Path.Combine(main,"summary.json"),
                Path.Combine(reports,"compat-run-20261229-2125","network","review.json"),
                Path.Combine(reports,"compat-run-20261229-2125","neo","index.json"),
                Path.Combine(main,"retest","summary.json")],Path.Combine(k16,"summary.json"),null,default);
        Assert.Equal(129,report.Environments);
        Assert.Equal(735,report.Total);
        Assert.Equal(149,report.Counts["PLAN_BLOCKED"]);
        var held=report.Decisions.Where(d=>d.Decision=="HOLD").Select(d=>d.Item.Id+" "+d.Sources[0].Detail).ToArray();
        Assert.True(held.Length==0,string.Join(", ",held));
        Assert.Equal(report.Pending,report.DriverCounts.Values.Sum());
        Assert.Equal(report.Pending+report.AdditionalPrerequisites,report.ExpandedDriverCounts.Values.Sum());
        Assert.True(report.DriverCounts["NOT_IMPLEMENTED"]>0);
        Assert.True(report.DriverCounts["NOT_INSTALLED"]>0);
        Assert.Equal(78,report.Decisions.Count(d=>d.Item.Layer=="L2" && d.Driver?.StartsWith("NOT_INSTALLED")==true));
        Assert.Equal(84,report.DriverCounts["NOT_IMPLEMENTED"]);
        Assert.Equal(19,report.Decisions.Count(d=>d.Item.Case=="K04" && d.Driver?.StartsWith("NOT_INSTALLED")==true));
        Assert.Equal(14,report.Decisions.Count(d=>d.Item.Case=="K03" && d.Driver?.StartsWith("NOT_INSTALLED")==true));
        Assert.Equal(2,report.Decisions.Count(d=>d.Item.Case=="K02" && d.Driver?.StartsWith("NOT_INSTALLED")==true));
        Assert.Equal(69,report.Decisions.Count(d=>d.Item.Case=="K16" && d.Decision=="HISTORICAL"));
        Assert.Equal(42,report.Decisions.Count(d=>d.Item.Kind=="native" && d.Item.Deployment=="mod-addon" &&
            d.Item.Case=="server" && d.Decision=="HISTORICAL"));
        foreach(var id in new[]{"V35","V42"})
        {
            Assert.Equal("PARTIAL",report.Decisions.Single(d=>d.Item.Id==id).Decision);
            Assert.Equal("NOT_RUN",report.Decisions.Single(d=>d.Item.Id==id+".K14").Decision);
        }
        Assert.DoesNotContain(report.Decisions,d=>d.Item.Kind=="hybrid" && d.Item.Layer=="L4" && d.Decision=="HISTORICAL");
        Assert.DoesNotContain(report.Decisions,d=>d.Item.Case=="K17" && d.Decision=="HISTORICAL");
        Assert.Equal(10,report.Decisions.Count(d=>d.Decision=="TARGET_CHANGED" &&
            d.Sources.Any(s=>s.Type=="legacy-graphics" && s.Status is "PASS" or "UNSTABLE")));
        Assert.Contains(report.Decisions.Single(d=>d.Item.Id=="V16A.K18.V16").Sources,s=>s.Status=="UNSTABLE");
    }
}
