using Runner.Services.Compatibility;

namespace Runner.Tests;

public sealed class SoloExtraTests
{
    private static MatrixItem Item(string id, string loader, string mc, string build) =>
        new($"{id}.single.{id}", id, "native", mc, loader, build, "single", id, null,
            [new string('a', 64)], "L2", "client", loader, loader, build, "仅 ChatImage", "仅 ChatImage",
            ["boot","world","chat","media","gif"], [], [$"ChatImage-2.0.1+{mc}+{loader.ToLowerInvariant()}.jar"], "");

    [Theory]
    [InlineData("V24","1.21.9")]
    [InlineData("V25","1.21.10")]
    public void SixViewChecksRequireTheirOwnExplicitLease(string id, string mc)
    {
        var source = Item(id, "Fabric", mc, "0.20.1");
        var plan = new MatrixPlan("a", "b", [source]);
        string original = $"{id}.single-view.{id}", split = $"{id}.single-view-no-reload.{id}";
        var normal = NativePlan.AddClientVariants(plan, [original]);
        Assert.DoesNotContain(normal.Items, item => item.Id == split);
        var seven = normal.Items.Single(item => item.Id == original);
        Assert.Equal(new[] {"commands","parse","confirm","layout","history","reload","recovery"}, seven.Checks);
        var separate = NativePlan.AddClientVariants(plan, [split]);
        Assert.DoesNotContain(separate.Items, item => item.Id == original);
        var six = separate.Items.Single(item => item.Id == split);
        Assert.Equal(seven.Checks.Where(name => name != "reload"), six.Checks);
        Assert.True(ManagedCatalog.SupportsExtra(six));
        Assert.False(ManagedCatalog.SupportsExtra(six with { Checks = seven.Checks }));
        Assert.False(ManagedCatalog.SupportsExtra(seven with { Checks = six.Checks }));
        Assert.False(ManagedCatalog.SupportsExtra(six with { Id = original }));
        Assert.False(ManagedCatalog.SupportsExtra(six with { Checks = ["commands"] }));
        Assert.False(ManagedCatalog.SupportsExtra(six with { Controls = ["G1"] }));
        Assert.Equal(seven.JarHashes, six.JarHashes);
        Assert.Empty(NativePlan.Gaps(separate, null));
    }

    [Theory]
    [InlineData("V23","Fabric","1.21.8","0.20.1")]
    [InlineData("V26","Fabric","26.1.2","0.20.1")]
    [InlineData("V41","Forge","1.20.1","47.4.32")]
    public void RejectOtherSplitTargets(string id, string loader, string mc, string build)
    {
        var source = Item(id, loader, mc, build);
        Assert.Throws<InvalidDataException>(() => ManagedCatalog.ExtraItem(source, "single-view-no-reload"));
    }

    [Theory]
    [InlineData("V31","Forge","1.16.5","36.2.34",5)]
    [InlineData("V41","Forge","1.20.1","47.4.32",7)]
    [InlineData("V58","NeoForge","26.3","26.3.0.119",7)]
    [InlineData("V09","Fabric","1.20.1","0.20.1",7)]
    [InlineData("V30","Fabric","26.4.1","0.20.1",7)]
    public void ExplicitVariantsRequireAnExactBranch(string id, string loader, string mc, string build, int count)
    {
        MatrixItem item = Item(id,loader,mc,build);
        MatrixPlan plan = new("a","b",[item]);
        Assert.Single(NativePlan.AddClientVariants(plan,[item.Id]).Items);
        string target = $"{id}.single-view.{id}";
        var extra = NativePlan.AddClientVariants(plan,[target]).Items.Single(i => i.Id==target);
        Assert.Equal(count,extra.Checks.Length);
        Assert.Equal(id!="V31",extra.Checks.Contains("reload"));
        Assert.Equal(id!="V31",extra.Checks.Contains("commands"));
        Assert.True(ManagedCatalog.SupportsExtra(extra));
        Assert.False(ManagedCatalog.SupportsExtra(extra with { Minecraft="1.0" }));
        Assert.False(ManagedCatalog.SupportsExtra(extra with { Checks=["boot"] }));
        Assert.False(ManagedCatalog.SupportsExtra(extra with { Deployment="mod-addon" }));
        Assert.False(ManagedCatalog.SupportsExtra(extra with { Controls=["G1"] }));
        Assert.False(ManagedCatalog.SupportsExtra(extra with { Build="unknown" }));
        Assert.False(ManagedCatalog.SupportsExtra(item));
        Assert.False(ManagedCatalog.SupportsSolo(extra));
        Assert.False(ManagedCatalog.SupportsFabric(extra));
    }

    [Fact]
    public void ExtraFabricRequiresMinimalInstallation()
    {
        var item = ManagedCatalog.ExtraItem(Item("V09","Fabric","1.20.1","0.20.1"),"single-view");
        Dictionary<string,string> files = new()
        {
            ["game/client.jar"]=new('a',64),["client.json"]=new('b',64),["py/python.exe"]=new('c',64),
            ["observer.jar"]=new('d',64),["j17/bin/java.exe"]=new('e',64),["assets/indexes/1.json"]=new('f',64),
            ["mods/"+item.Jars[0]]=item.JarHashes[0]
        };
        ManagedCatalog.ValidateExtra(item,17,files);
        foreach (var key in new[]{"api/fabric-api.jar","addon/foreign.jar","mods/duplicate.jar","server/level.dat"})
            Assert.Throws<InvalidDataException>(()=>ManagedCatalog.ValidateExtra(item,17,new(files){[key]=new('f',64)}));
        Assert.Throws<InvalidDataException>(()=>ManagedCatalog.ValidateExtra(item,21,files));
        Assert.Throws<InvalidDataException>(()=>ManagedCatalog.ExtraItem(Item("V45","NeoForge","1.20.3","20.3.8-beta"),"single-view"));
    }
    [Theory]
    [InlineData("V09","Fabric","1.20.1","0.20.1",16)]
    [InlineData("V31","Forge","1.16.5","36.2.34",14)]
    [InlineData("V04","Fabric","1.19.1","0.20.1",17)]
    [InlineData("V35","Forge","1.19","41.1.0",17)]
    [InlineData("V58","NeoForge","26.3","26.3.0.119",16)]
    public void ExtraPlanIsDisjointAndOnlyLegacyVersionsAllowPreview(string id,string loader,string mc,string version,int count)
    {
        var source=Item(id,loader,mc,version);
        var request=ManagedCatalog.ExtraCases.Where(c=>c!="single-preview" || count==17)
            .Select(c=>$"{id}.{c}.{id}").ToArray();
        var extras=NativePlan.AddClientVariants(new MatrixPlan("a","b",[source]),request).Items.Where(i=>i!=source).ToArray();
        Assert.Equal(request,extras.Select(i=>i.Id));
        Assert.All(extras, i=>Assert.True(ManagedCatalog.SupportsExtra(i)));
        Assert.Equal(count,extras.Sum(i=>i.Checks.Length));
        Assert.Equal(count,extras.SelectMany(i=>i.Checks).Distinct().Count());
        Assert.Empty(source.Checks.Intersect(extras.SelectMany(i=>i.Checks)));
        if(count!=17) Assert.Throws<InvalidDataException>(()=>ManagedCatalog.ExtraItem(source,"single-preview"));
    }

}
