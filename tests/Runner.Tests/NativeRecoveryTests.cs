using Runner.Services.Compatibility;

namespace Runner.Tests;

public sealed class NativeRecoveryTests : MatrixFixture
{
    private MatrixPlan Resolve(params string[] ids) =>
        MatrixRuntime.Resolve(new ManagedPlan(2,"faults",ids), Csv, Manifest, default);

    [Fact]
    public void OnlyExplicitNativeCasesExpandAndShareOneL3()
    {
        string[] ids = Enumerable.Range(2,6).Select(n=>$"V33.R0{n}.V33").ToArray();
        var plan = Resolve(ids);
        Assert.Equal(["V33.mod-server",.. ids],plan.Items.Select(i=>i.Id));
        foreach (var item in plan.Items.Skip(1))
        {
            Assert.True(NativeRecoveryCases.Accepts(item));
            Assert.True(ManagedCatalog.SupportsNetwork(item));
            Assert.Equal([item.Case],item.Checks);
            Assert.Equal(["V33.mod-server"],MatrixRuntime.Prerequisites(item));
            Assert.False(NativeRecoveryCases.Accepts(item with { Deployment="dual" }));
            Assert.False(NativeRecoveryCases.Accepts(item with { Controls=["G1"] }));
            Assert.False(NativeRecoveryCases.Accepts(item with { ClientBuild="wrong" }));
            Assert.False(NativeRecoveryCases.Accepts(item with { Jars=["one","two"] }));
            Assert.False(NativeRecoveryCases.Accepts(item with { Kind="hybrid" }));
            Assert.False(NativeRecoveryCases.Accepts(item with { Checks=["N01","R02"] }));
        }
    }

    [Fact]
    public void RejectsAliasesAddonsAndCrossLoaderTargets()
    {
        foreach (var id in new[]{"V33.R03.V34","P03.R04.V33","V33A.R05.V33","V33.R08.V33","V33.R01.V33"})
            Assert.Throws<ArgumentException>(() => Resolve(id));
        Assert.NotNull(Resolve("V01.R06.V01").Items.Last().Blocker);
        Assert.DoesNotContain(MatrixPlan.Load(Csv,Manifest,null,default).Items,NativeRecoveryCases.Accepts);
        var old=Resolve("V33.network-full.V33");
        Assert.Equal(2,old.Items.Length);
        Assert.DoesNotContain(old.Items,NativeRecoveryCases.Accepts);
        Assert.Equal(["N01","N02","N03","N04","N05","N06","R01"],old.Items.Last().Checks);
    }
}
