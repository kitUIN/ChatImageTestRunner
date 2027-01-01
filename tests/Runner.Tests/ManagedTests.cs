using System.Security.Cryptography;
using Runner.Core;
using Runner.Services.Compatibility;

namespace Runner.Tests;

public sealed class ManagedTests : MatrixFixture
{
    [Fact]
    public void ExactMatrixItemsDeduplicateTheirOwnServer()
    {
        var plan=MatrixPlan.Load(Csv,Manifest,"P03.K16.V33,P03.K16.V01",default);
        Assert.Equal(["P03","P03.K16.V33","P03.K16.V01"],plan.Items.Select(i=>i.Id));
        Assert.Null(plan.Items[1].Blocker);
        Assert.NotNull(plan.Items[2].Blocker);
        Assert.Throws<ArgumentException>(()=>MatrixPlan.Load(Csv,Manifest,"P03.K16.V88",default));
    }

    [Fact]
    public void NeverTrustCommandFieldsEvenWithValidIdAndHash()
    {
        var path=Path.Combine(root.FullName,"plan.json");
        File.WriteAllText(path,"""{"version":2,"items":["P03.K16.V33"],"name":"test","command":"calc.exe"}""");
        Assert.Throws<System.Text.Json.JsonException>(()=>ManagedPlan.Read(path));
        File.WriteAllText(path,"""{"version":2,"items":["P03.K16.V33"],"name":"test","artifacts":{"V33":"bad"}}""");
        Assert.Throws<InvalidDataException>(()=>ManagedPlan.Read(path));
        var plan=new ManagedPlan(2,"test",["P03.K16.V33"],new(){["V33"]=new string('1',64)});
        Assert.Throws<InvalidDataException>(()=>MatrixRuntime.Open(plan,Path.Combine(root.FullName,"catalog.json"),default));
    }

    [Fact]
    public void PinnedPublisherBindsCatalogAdapterAndOptionalBinary()
    {
        using var key=ECDsa.Create();
        var catalog=Protocol.Digest("catalog");
        var grant=new CatalogGrant(1,catalog,ManagedEnvironment.AdapterHash,1,new(Protocol.Digest("update"),4096));
        var approval=CatalogTrust.Sign(key,grant);
        var pin=Protocol.Hash(approval.PublicKey);
        Assert.Equal(grant,CatalogTrust.Validate(approval,pin,catalog,grant.Adapter));
        Assert.Throws<InvalidDataException>(()=>CatalogTrust.Validate(approval,pin,Protocol.Digest("different"),grant.Adapter));
        Assert.Throws<InvalidDataException>(()=>CatalogTrust.Validate(approval with { Grant=grant with {Update=null} },pin,catalog,grant.Adapter));
        Assert.Throws<InvalidDataException>(()=>CatalogTrust.Validate(approval,Protocol.Digest("someone else"),catalog,grant.Adapter));
    }

    [Fact]
    public void AdmissionSeparatesCpuMemoryDiskAndGpuPressure()
    {
        var items=MatrixPlan.Load(Csv,Manifest,"P03.K16.V33",default).Items;
        var budget=new MatrixBudget();
        var sample=new CompatCapacity(16,10,24000,48000,new("test",10,8192,4000));
        string? Limit(int i,CompatCapacity data)=>budget.Limit(items[i],data,0,4,0,12000,30000);
        Assert.Null(Limit(1,sample));
        Assert.NotNull(Limit(1,sample with {Gpu=sample.Gpu! with {FreeMb=2000}}));
        Assert.NotNull(Limit(1,sample with {Gpu=sample.Gpu! with {Busy=95}}));
        Assert.Null(Limit(0,sample with {Gpu=sample.Gpu! with {Busy=95}}));
        Assert.NotNull(Limit(0,sample with {CpuPercent=95}));
        Assert.NotNull(budget.Limit(items[1],sample,0,4,0,5631,10000));
        Assert.NotNull(budget.Limit(items[1],sample,0,4,0,8192,4095));
    }

    [Theory]
    [InlineData("sampling gap 305.124 ms","RESOURCE_LIMIT")]
    [InlineData("HTTP HttpRequestException","NETWORK_FAILURE")]
    [InlineData("fmlcore not found","ENVIRONMENT_FAILURE")]
    [InlineData("主节点拒绝证据","INFRASTRUCTURE_FAILURE")]
    [InlineData("NameError","DRIVER_FAILURE")]
    [InlineData("GET before first permitted hover","PRODUCT_FAILURE")]
    [InlineData("unknown failure","INCONCLUSIVE")]
    public void UnknownEvidenceIsNotAProductVerdict(string text,string expected) =>
        Assert.Equal(expected, MatrixFailure.Classify("FAIL",text).Category);

    [Fact]
    public async Task RestartRemovesOnlyOwnedEphemeralPermissionsAndRetainsDiagnostics()
    {
        string id = Guid.NewGuid().ToString("N");
        var dir = root.FullName;
        var workspace = ManagedEnvironment.Workspace(dir,id);
        var marker = Path.Combine(root.CreateSubdirectory("managed-active").FullName,id);
        var first = Directory.CreateDirectory(Path.Combine(workspace,"s","20261230-123456-abcdef12","server")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(workspace,"instances","20261230-123456-abcdef13","server")).FullName;
        try
        {
            File.WriteAllText(marker,"");
            File.WriteAllText(Path.Combine(workspace,"local-permission"),id);
            File.WriteAllText(Path.Combine(first,"eula.txt"),"# Temporary local server authorization\neula=true\n");
            File.WriteAllText(Path.Combine(first,"server.log"),"diagnostic");
            File.WriteAllText(Path.Combine(other,"eula.txt"),"user-managed");
            ManagedEnvironment.RecoverPermissions(dir);
            Assert.False(File.Exists(marker));
            Assert.False(File.Exists(Path.Combine(workspace,"local-permission")));
            Assert.False(File.Exists(Path.Combine(first,"eula.txt")));
            Assert.True(File.Exists(Path.Combine(first,"server.log")));
            Assert.Equal("user-managed", File.ReadAllText(Path.Combine(other,"eula.txt")));
        }
        finally { await ManagedEnvironment.CleanAsync(dir,id); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkspaceCleanupRetriesTransientWindowsLocks(bool readOnly)
    {
        if (!OperatingSystem.IsWindows()) return;
        string id = Guid.NewGuid().ToString("N");
        string workspace = ManagedEnvironment.Workspace(root.FullName,id);
        var bin = Directory.CreateDirectory(Path.Combine(workspace,"env","j17","bin"));
        string file = Path.Combine(bin.FullName,"extnet.dll");
        File.WriteAllText(file,"fixture");
        try
        {
            if (readOnly) File.SetAttributes(file, FileAttributes.ReadOnly);
            Task cleanup;
            using (var handle = readOnly ? null : File.OpenRead(file))
            {
                cleanup = ManagedEnvironment.CleanAsync(root.FullName,id);
                Assert.False(cleanup.IsCompleted);
            }
            if (readOnly) File.SetAttributes(file, FileAttributes.Normal);
            await cleanup;
            Assert.False(Directory.Exists(workspace));
            await ManagedEnvironment.CleanAsync(root.FullName,id);
        }
        finally
        {
            if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal);
            await ManagedEnvironment.CleanAsync(root.FullName,id);
        }
    }

    [Fact]
    public async Task WorkspaceCleanupReportsPersistentWindowsDenial()
    {
        if (!OperatingSystem.IsWindows()) return;
        string id = Guid.NewGuid().ToString("N");
        string workspace = ManagedEnvironment.Workspace(root.FullName,id);
        Directory.CreateDirectory(workspace);
        string file = Path.Combine(workspace,"java.exe");
        File.WriteAllText(file,"fixture");
        try
        {
            File.SetAttributes(file, FileAttributes.ReadOnly);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                ManagedEnvironment.CleanAsync(root.FullName,id).WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.True(File.Exists(file));
        }
        finally
        {
            if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal);
            await ManagedEnvironment.CleanAsync(root.FullName,id);
        }
    }

    [Fact]
    public void WindowsStagingDoesNotInheritDeepDataDirectory()
    {
        string root = ManagedEnvironment.Workspace(Path.Combine(Path.GetTempPath(),new string('a',198)),Guid.NewGuid().ToString("N"));
        Assert.True(root.Length<110);
        Assert.Throws<InvalidDataException>(()=>ManagedEnvironment.Workspace(root,"../../"));
    }
}
