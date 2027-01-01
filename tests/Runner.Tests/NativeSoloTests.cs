using Runner.Services.Compatibility;

namespace Runner.Tests;

public sealed class NativeSoloTests
{
    private static MatrixItem Item(string id, string loader, string mc, string build) =>
        new($"{id}.single.{id}", id, "native", mc, loader, build, "single", id, null,
            [new string('a', 64)], "L2", "client", loader, loader, build, "仅 ChatImage", "仅 ChatImage",
            ["boot","world","chat","media","gif"], [], [$"ChatImage-2.0.1+{mc}+{loader.ToLowerInvariant()}.jar"], "");

    [Theory]
    [InlineData("V31","Forge","1.16.5","36.2.34",8)]
    [InlineData("V41","Forge","1.20.1","47.4.32",17)]
    [InlineData("V42","Forge","1.20.2","48.1.0",17)]
    [InlineData("V50","NeoForge","1.21.1","21.1.269",21)]
    [InlineData("V54","NeoForge","1.21.5","21.5.101",21)]
    [InlineData("V58","NeoForge","26.3","26.3.0.119",25)]
    public void RequiresIndependentObserverAndExactBranch(string id, string loader, string mc, string build, int java)
    {
        var item = Item(id, loader, mc, build);
        Assert.True(ManagedCatalog.SupportsSolo(item));
        Assert.StartsWith("NOT_INSTALLED ", ManagedEnvironment.DriverStatus(item));
        Assert.False(ManagedCatalog.SupportsSolo(item with { Layer="L4" }));
        Assert.False(ManagedCatalog.SupportsSolo(item with { Jars=[item.Jars[0].Replace("2.0.1+", "2.0.0+")] }));
        Assert.False(ManagedCatalog.SupportsSolo(item with { Case="network" }));
        Assert.False(ManagedCatalog.SupportsSolo(item with { Controls=["G1"] }));
        Assert.False(ManagedCatalog.SupportsSolo(item with { ClientBuild="other" }));
        Assert.False(ManagedCatalog.SupportsSolo(item with { Checks=["boot"] }));
        Assert.False(ManagedCatalog.SupportsSolo(item with { Client="V99" }));
        var files = new Dictionary<string,string>
        {
            ["observer.jar"]=new('a',64), ["py/python.exe"]=new('b',64), ["client.json"]=new('c',64),
            [$"j{java}/bin/java.exe"]=new('d',64), [ "game/libraries/a.jar"]=new('e',64),
            ["assets/indexes/1.json"]=new('f',64), ["mods/"+item.Jars[0]]=item.JarHashes[0]
        };
        ManagedCatalog.ValidateSolo(item,java,files);
        Assert.Throws<InvalidDataException>(()=>ManagedCatalog.ValidateSolo(item,java+1,files));
        foreach (var extension in new[] {"api/extra.jar","mods/extra.jar","network.json","server/level.dat"})
            Assert.Throws<InvalidDataException>(() =>
                ManagedCatalog.ValidateSolo(item,java,new(files) {[extension]=new('f',64)}));
        files.Remove("observer.jar");
        Assert.Throws<InvalidDataException>(()=>ManagedCatalog.ValidateSolo(item,java,files));
    }

    [Fact]
    public void UnknownAndBlockedBuildsDoNotBecomeRunnable()
    {
        Assert.False(ManagedCatalog.SupportsSolo(Item("V45","NeoForge","1.20.3","20.3.8-beta")));
        Assert.False(ManagedCatalog.SupportsSolo(Item("V41","Forge","1.20.1","47.3.22")));
        Assert.False(ManagedCatalog.SupportsSolo(Item("V99","Forge","1.20.1","47.4.32")));
        Assert.False(ManagedCatalog.SupportsSolo(Item("V41","Fabric","1.20.1","0.20.1")));
    }
}
