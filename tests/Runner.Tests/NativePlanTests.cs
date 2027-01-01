using Runner.Services.Compatibility;

namespace Runner.Tests;

public sealed class NativePlanTests : MatrixFixture
{
    private ManagedPlan Request(params string[] ids) => new(2, "native-scope", ids);

    [Fact]
    public void ExactSelectionKeepsCleanPrerequisitesAndSplitsProfiles()
    {
        string file=Path.Combine(root.FullName,"candidates.json");
        var scope=Request("V33.network.V33","V01.single.V01","P03.K16.V33","P03.K16.V01");
        var result=NativePlan.Prepare(scope,Csv,Manifest,null,true,file,default);
        Assert.Equal("CANDIDATES",result.Stage);
        Assert.Equal(7,result.Total);
        Assert.Equal(4,result.Selected);
        Assert.Contains(result.Deferred,g=>g.Id=="V01.single-minimal.V01");
        Assert.Contains(result.Deferred,g=>g.Id=="P03.K16.V01");
        var selected=ManagedPlan.Read(file);
        Assert.Equal(2,selected.Products!.Count);
        Assert.Equal(["P03","P03.K16.V33","V33.mod-server","V33.network-full.V33"],selected.Items);
        var items=MatrixRuntime.Resolve(selected,Csv,Manifest,default).Items;
        Assert.DoesNotContain(items,i=>i.Deployment=="mod-addon" || i.Controls.Length!=0);
        Assert.Throws<IOException>(()=>NativePlan.Prepare(scope,Csv,Manifest,null,true,file,default));
        File.AppendAllText(Csv,"\n");
        Assert.Throws<InvalidDataException>(()=>MatrixRuntime.Resolve(selected,Csv,Manifest,default));
    }

    [Theory]
    [InlineData("V33")]
    [InlineData("V33.K01.V33")]
    [InlineData("V33A.network.V33")]
    [InlineData("P03.K17.V33")]
    public void RejectsThirdPartyDeployments(string id) =>
        Assert.Throws<InvalidDataException>(()=>NativePlan.Prepare(Request(id),Csv,Manifest,null,false,null,default));

    [Fact]
    public void NeverFabricatesAReceiptOrEmptyQueue()
    {
        string file=Path.Combine(root.FullName,"empty.json");
        var result=NativePlan.Prepare(Request("V01.single.V01"),Csv,Manifest,null,true,file,default);
        Assert.Equal(2,result.Deferred.Length);
        Assert.Equal(0,result.Selected);
        Assert.Null(result.Output);
        Assert.False(File.Exists(file));
        Assert.Throws<InvalidDataException>(()=>MatrixRuntime.Resolve(Request("V33.single-minimal.V33"),Csv,Manifest,default));
        Assert.Throws<ArgumentException>(()=>NativePlan.Prepare(Request("V33.network.V33") with
            {ReuseBatch=Guid.NewGuid().ToString("N")},Csv,Manifest,null,true,null,default));
    }

    [Fact]
    public void MissingServerMakesCorrespondingNetworkIneligible()
    {
        var plan=MatrixRuntime.Resolve(Request("P03.K16.V33","V33.network.V33"),Csv,Manifest,default);
        var gaps=NativePlan.Gaps(plan,new() {["V33.mod-server"]="no server"});
        Assert.Equal(2,gaps.Count);
        Assert.Contains("V33.mod-server",gaps["V33.network.V33"]);
        Assert.DoesNotContain("P03.K16.V33",gaps.Keys);
    }

    [Fact]
    public void MinimalFabricUsesSeparateIdAndDriverAndCannotUseForge()
    {
        var plan=MatrixRuntime.Resolve(Request("V01.single.V01","V01.single-minimal.V01"),Csv,Manifest,default);
        Assert.Equal(["single-minimal","single"],plan.Items.Select(i=>i.Case));
        Assert.All(plan.Items,i=>Assert.True(ManagedCatalog.SupportsFabric(i)));
        Assert.False(ManagedCatalog.SupportsFabric(plan.Items[0] with {ClientLoader="Forge"}));
    }

    [Theory]
    [InlineData("V09.single-minimal.V09","client-proof.json")]
    [InlineData("V24.single-view-no-reload.V24","client-proof.json")]
    [InlineData("V25.single-view-no-reload.V25","client-proof.json")]
    [InlineData("V09.network-full.V09","network-proof.json")]
    public void ExtendedArchivesRequireTheirMatchingReplayIndex(string id, string index)
    {
        // Archive validation runs after receipt validation. Use a structural fixture to test routing only.
        var lease = new MatrixLease(new string('a',32),id,"local",1,new string('b',32),
            new(new string('c',64),new string('d',64),false));
        string source = root.CreateSubdirectory("capture").FullName;
        byte[] receipt = """{"evidence":{},"binding":{"id":"original"},"sessions":[]}"""u8.ToArray();
        File.WriteAllBytes(Path.Combine(source,"receipt.json"),receipt);
        var archive = MatrixArchive.Pack(root.FullName,lease,source,null);
        var missing = Assert.Throws<InvalidDataException>(()=>MatrixArchive.Verify(root.FullName,lease,archive,receipt));
        Assert.Contains(index,missing.Message);
        lease=lease with {Challenge=new string('e',32)};
        File.WriteAllText(Path.Combine(source,index),"""{"binding":{"id":"different"},"sessions":[]}""");
        archive=MatrixArchive.Pack(root.FullName,lease,source,null);
        Assert.Throws<InvalidDataException>(()=>MatrixArchive.Verify(root.FullName,lease,archive,receipt));
        lease=lease with {Challenge=new string('f',32)};
        File.WriteAllBytes(Path.Combine(source,index),receipt);
        archive=MatrixArchive.Pack(root.FullName,lease,source,null);
        MatrixArchive.Verify(root.FullName,lease,archive,receipt);
    }

    [Fact]
    public void PipelineFavoursFreeGraphicsThenSharedPrerequisiteWhilePreservingTies()
    {
        new MatrixSettings(Strategy:"pipeline").Validate();
        new MatrixBudget(Strategy:"pipeline").Validate();
        var p=MatrixRuntime.Resolve(Request("P03.K16.V33","V33.network.V33","V33.single.V33"),Csv,Manifest,default);
        var items=p.Items.ToDictionary(i=>i.Id);
        var more=items["P03.K16.V33"] with {Id="P03.K16.V34", Client="V34"};
        items.Add(more.Id,more);
        var pending=items.Keys.ToDictionary(i=>i,_=>DateTimeOffset.MinValue);
        string[] Order(params MatrixItem[] running)=>MatrixCoordinator.PipelineOrder(pending,items,running,
            id=>items[id].Layer is "L3" ? 240 : items[id].Layer is "L4" ? 180 : 60).Select(k=>k.Key).ToArray();
        Assert.Equal("P03.K16.V33",Order()[0]);
        var busy=Order(items["V33.single.V33"]);
        Assert.Equal("P03",busy[0]);
        Assert.Equal("V33.mod-server",busy[1]);
        Assert.Equal(pending.Count,busy.Distinct().Count());
    }
}
