using Runner.Services.Compatibility;

namespace Runner.Tests;

public sealed class NativeRosterTests
{
    private static MatrixItem Client(string target, string mc, string loader, string version, string test)
    {
        bool plugin=test=="K16";
        var id = plugin ? "P30" : target;
        return new MatrixItem($"{id}.{test}.{target}", id, plugin?"plugin":"native", mc,
            plugin?"Paper":loader, plugin?"#278":version, test, target, null, [new string('a',64)], "L4",
            plugin?"plugin":"mod",loader,loader,version,"","",[test],[],["ChatImage-2.0.1+dummy.jar"],"");
    }

    [Theory]
    [InlineData("V28","26.3","Fabric","0.20.1")]
    [InlineData("V58","26.3","NeoForge","26.3.0.119")]
    [InlineData("V29","26.4","Fabric","0.20.1")]
    [InlineData("V30","26.4.1","Fabric","0.20.1")]
    public void OnlyNativeLoopbackAndExactP30NeedLocalPlayers(string key,string mc,string loader,string version)
    {
        foreach (var check in new[] { "network","network-full","R02","R03","R04","R05","R06","R07" })
        {
            var item=Client(key,mc,loader,version,check);
            Assert.True(ManagedEnvironment.NeedsRoster(item));
            Assert.False(ManagedEnvironment.NeedsRoster(item with { Layer="L3" }));
            Assert.False(ManagedEnvironment.NeedsRoster(item with { Layer="L2" }));
            Assert.False(ManagedEnvironment.NeedsRoster(item with { Kind="hybrid" }));
            Assert.False(ManagedEnvironment.NeedsRoster(item with { Controls=["G1"] }));
            Assert.False(ManagedEnvironment.NeedsRoster(item with { Deployment="mod-addon" }));
            Assert.False(ManagedEnvironment.NeedsRoster(item with { ClientBuild="changed" }));
        }
        var paper=Client(key,mc,loader,version,"K16");
        Assert.Equal(mc=="26.3",ManagedEnvironment.NeedsRoster(paper));
        Assert.False(ManagedEnvironment.NeedsRoster(paper with { Build="#279" }));
        Assert.False(ManagedEnvironment.NeedsRoster(paper with { Server="Leaves" }));
        Assert.False(ManagedEnvironment.NeedsRoster(Client(key,mc,loader,version,"K15")));
        Assert.False(ManagedEnvironment.NeedsRoster(Client(key,mc,loader,version,"single")));
    }

    [Fact]
    public void LegacyAndUnrelatedAdaptersStillContainTheirOriginalScriptsOnly()
    {
        Assert.False(ManagedEnvironment.NeedsRoster(null));
        Assert.False(ManagedEnvironment.NeedsRoster(Client("V27","26.2","Fabric","0.20.1","network-full")));
        Assert.False(ManagedEnvironment.NeedsRoster(Client("V57","26.2","NeoForge","26.2.0.95","K16")));
        Assert.Equal("0f0901f96367799619eb06be09753bfde5f6833b52de7eec13aecaea4a82316b",ManagedEnvironment.LegacyHash);
        Assert.DoesNotContain("roster_driver.py",ManagedEnvironment.LegacyAdapter.Keys);
        Assert.DoesNotContain("roster_driver.py",ManagedEnvironment.BaseAdapter.Keys);
        Assert.Contains("roster_driver.py",ManagedEnvironment.Adapter.Keys);
        Assert.NotEqual(ManagedEnvironment.BaseHash,ManagedEnvironment.AdapterHash);
        foreach (var pair in ManagedEnvironment.BaseAdapter)
            Assert.Equal(pair.Value,ManagedEnvironment.Adapter[pair.Key]);
    }
}
