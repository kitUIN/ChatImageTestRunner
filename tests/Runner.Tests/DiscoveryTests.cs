using System.Security.Cryptography;
using Runner.Core;
using Runner.Minecraft;
using Runner.Network;
using Runner.Services;
using Runner.Services.Compatibility;

namespace Runner.Tests;

public sealed class DiscoveryTests : MatrixFixture
{
    private string FileAt(string name) => Path.Combine(root.FullName,name);
    private MatrixRuntime Runtime(bool allow = false, string? extraPath = null)
    {
        var plan = MatrixPlan.Load(Csv,Manifest,"P03.K16.V33",default);
        var folder = root.CreateSubdirectory("objects");
        Artifact Put(byte[] data)
        {
            var hash = Protocol.Hash(data);
            File.WriteAllBytes(Path.Combine(folder.FullName,hash),data);
            return new(hash,data.Length);
        }
        var profiles = new Dictionary<string,Profile>();
        foreach (var item in plan.Items)
        {
            var files = item.Jars.Select(file =>
            {
                var obj = Put(File.ReadAllBytes(FileAt("2.0.0/" + file)));
                return new RuntimeFile("mods/" + file,obj.Sha256,obj.Size);
            }).ToArray();
            if (extraPath != null) files = [.. files, files[0] with { Path = extraPath }];
            profiles[item.Id] = new(Put(System.Text.Encoding.UTF8.GetBytes(Protocol.Encode(files))),17,
                Protocol.Digest("core"),Protocol.Digest("server"),Protocol.Digest("env"));
        }
        var catalog = FileAt("catalog.json");
        File.WriteAllText(catalog,Protocol.Encode(new EnvironmentIndex(1,"2.0.0",plan.PlanHash,plan.ManifestHash,profiles)));
        return MatrixRuntime.Open(new(2,"test",["P03.K16.V33"]),catalog,default,loopback:allow);
    }

    [Fact]
    public async Task RepeatedManifestsRetainFirstSeenOrderAndValidateEveryItemAndObject()
    {
        var runtime = Runtime(extraPath: "copy/shared.jar");
        var pack = runtime.EnvironmentPack!;
        var plan = runtime.Plan;
        var item = plan.Items.Single(i => i.Case == "K16");
        var repeated = plan with { Items = [.. plan.Items, item] };
        var expected = plan.Items.SelectMany(i => i.JarHashes).Distinct().ToArray();
        await using var worker = new RunnerHost(FileAt("agent"), false, true, false);
        Assert.Equal(expected, await pack.AuditAsync(worker, repeated, default));

        var source = File.ReadAllBytes(FileAt("objects/" + expected[0]));
        var cached = FileAt("agent/objects/" + expected[0]);
        File.WriteAllBytes(cached, source);
        Assert.Equal(expected.Skip(1), await pack.AuditAsync(worker, repeated, default));
        source[0] ^= 1;
        File.WriteAllBytes(cached, source);
        Assert.Equal(expected, await pack.AuditAsync(worker, repeated, default));

        var changed = item with { JarHashes = [Protocol.Digest("wrong product"), .. item.JarHashes.Skip(1)] };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            pack.AuditAsync(worker, plan with { Items = [.. plan.Items, changed] }, default));
    }

    [Theory]
    [InlineData("/invalid")]
    [InlineData("invalid/")]
    [InlineData("nested//name")]
    [InlineData("nested/../name")]
    [InlineData("nested/CON.txt")]
    [InlineData("nested/Eula.Json")]
    [InlineData("nested/name.")]
    [InlineData("nested/name ")]
    [InlineData("nested/name:stream")]
    [InlineData("nested/name\\file")]
    public void ManifestValidationStillRejectsInvalidSegments(string path) =>
        Assert.Throws<InvalidDataException>(() => Runtime(extraPath: path));

    [Fact]
    public async Task LegacyAgentGetsOnlyManifestsAndCannotClaimReadinessOrStartGame()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var matrix = Runtime(true);
        await using var host = new RunnerHost(FileAt("leader"),true,true,false);
        host.SetDiscovery(matrix);
        await host.ListenAsync("https://127.0.0.1:0");
        await using var worker = new NodeClient(FileAt("worker"));
        await worker.PairAsync(host.Address,host.Fingerprint,host.CreatePairingCode(),"test",limit.Token);
        async Task<MatrixReply> Send(MatrixRequest request)
        {
            string json = Protocol.Encode(request);
            Assert.DoesNotContain("discovery",json);
            return Protocol.Decode<MatrixReply>(await worker.ExchangeAsync(MatrixRequest.Prefix + json,limit.Token));
        }
        var offer = await Send(new("catalog"));
        Assert.True(offer.Environment!.Audit);
        Assert.Null(offer.Lease);
        await using var manifest = await worker.DownloadAsync(offer.Environment.Catalog.Sha256,0,limit.Token);
        Assert.True(manifest.CanRead);
        var jar = matrix.Plan.Items.First().JarHashes.First();
        await Assert.ThrowsAsync<HttpRequestException>(() => worker.DownloadAsync(jar,0,limit.Token));
        Assert.Equal("ack",(await Send(new("audit",Missing:[]))).Action);
        var report = await host.DiscoverAsync(TimeSpan.FromSeconds(3),limit.Token);
        Assert.Equal(1,report.Online);
        Assert.True(report.Tcp > 0 && report.Tls > 0);
        Assert.Equal(0,report.Ready);
        Assert.Equal("LEGACY_INVENTORY_ONLY",Assert.Single(report.Nodes).Status);
        await Assert.ThrowsAsync<InvalidOperationException>(() => host.RunMatrixAsync(matrix,new(),null,false,limit.Token));
        Assert.False(Directory.Exists(FileAt("leader/reports")));
    }

    [Theory]
    [InlineData(false,"CATALOG_MISMATCH")]
    [InlineData(true,"MISSING_RESOURCES")]
    public async Task PairedWorkerReportsLocalTrustAndCacheWithoutReceivingPayload(bool trusted, string expected)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var matrix = Runtime();
        await using var host = new RunnerHost(FileAt("host"),true,true,false);
        host.SetDiscovery(matrix);
        await host.ListenAsync("https://127.0.0.1:0");
        await using var agent = new RunnerHost(FileAt("agent"),false,true,false);
        await agent.PairAsync(host.Address,host.Fingerprint,host.CreatePairingCode(),"test");
        string trust = trusted ? matrix.EnvironmentPack!.Identity.Sha256 : Protocol.Digest("untrusted");
        var worker = agent.RunManagedWorkerAsync(trust,1,true,limit.Token);
        var result = await host.DiscoverAsync(TimeSpan.FromSeconds(12),limit.Token);
        var row = Assert.Single(result.Nodes);
        Assert.Equal(expected,row.Status);
        Assert.Equal("catalog",row.TrustMode);
        Assert.False(row.AutoUpdate);
        Assert.Equal(0,result.Ready);
        if (trusted)
        {
            Assert.Equal(2,row.Unapproved);
            Assert.Equal(2,Assert.Single(host.DiscoveryMissing()).Value.Length);
        }
        Assert.False(File.Exists(FileAt("agent/objects/" + matrix.Plan.Items[0].JarHashes[0])));
        await limit.CancelAsync();
        try { await worker; } catch (OperationCanceledException) { }
    }

    [Fact]
    public void DiscoverySeparatesAuthenticationSilentLegacyAndVerifiedReady()
    {
        var matrix = Runtime();
        var probe = new NodeDiscovery(matrix,false);
        var worker = new PairedDevice(Guid.NewGuid().ToString("N"),"test");
        DiscoveryResult Read(TransportSnapshot transport) => probe.Snapshot([worker],transport);
        Assert.Equal("NO_CONTACT",Read(new(0,0,0,[],[])).Status);
        Assert.Equal("TLS_NOT_ESTABLISHED",Read(new(1,0,0,[],[])).Status);
        Assert.Equal("AUTHENTICATION_REJECTED",Read(new(1,1,1,[],[])).Status);
        var connected = new TransportSnapshot(2,1,0,new() { [worker.Id]=1 },[worker.Id]);
        var offer = probe.Exchange(worker.Id,new("catalog"),1).Environment!;
        probe.Exchange(worker.Id,new("catalog"),1);
        Assert.Equal("LEGACY_NO_DIAGNOSTICS",Read(connected).Nodes.Single().Status);
        var signal = new DiscoverySignal(offer.Batch,"COMPLETE",Protocol.Digest("exe"),offer.Adapter,false,false,false);
        var health = new NodeHealth(true,true,true,true,8192,[17],["K16"],[],[],[],[]);
        var poll = new MatrixPoll(matrix.Plan.PlanHash,matrix.Plan.ManifestHash,matrix.Capabilities,["L3","L4"],
            new(8,1,12000,60000),health);
        var report = new MatrixRequest("audit",poll,Missing:[],Discovery:signal);
        Assert.Equal("stop",probe.Exchange(worker.Id,report with {Discovery=signal with {Session="stale"}},1).Action);
        Assert.Equal("ack",probe.Exchange(worker.Id,report,1).Action);
        Assert.Equal(1,Read(connected).Ready);
        Assert.Equal(0,Read(connected with {Connected=[]}).Ready);
        probe.Exchange(worker.Id,report with {Poll=poll with {Health=health with {Eula=false}}},1);
        Assert.Equal("PERMISSION_REQUIRED",Read(connected).Nodes.Single().Status);
        probe.Exchange(worker.Id,report with {Discovery=signal with {Adapter=Protocol.Digest("old")}},1);
        Assert.Equal("ADAPTER_MISMATCH",Read(connected).Nodes.Single().Status);
    }

    [Fact]
    public void UpgradeRequiresObservedTransferOrStartThenFreshAuthenticatedMatchingAgent()
    {
        var image = new Artifact(Protocol.Digest("updated CLI"),4096);
        var signal = new DiscoverySignal("session","COMPLETE",image.Sha256,ManagedEnvironment.AdapterHash,true,true,true);
        bool Confirm(DiscoverySignal candidate, int connected = 2) =>
            NodeDiscovery.ConfirmedUpdate(image,ManagedEnvironment.AdapterHash,candidate,1,connected);
        Assert.True(Confirm(signal));
        Assert.False(Confirm(signal,1));
        Assert.False(Confirm(signal with { Cli = Protocol.Digest("old") }));
        Assert.False(Confirm(signal with { Adapter = Protocol.Digest("other") }));
        Assert.False(Confirm(signal with { Publisher = false }));
        Assert.False(Confirm(signal with { AutoUpdate = false }));
        Assert.False(Confirm(signal with { Installed = false }));
        Assert.False(Confirm(signal with { Phase = "UPDATING" }));
        Assert.False(NodeDiscovery.ConfirmedUpdate(image,signal.Adapter,signal,null,2));
        Assert.Throws<InvalidDataException>(() => new NodeDiscovery(Runtime(),true));
    }

    [Fact]
    public void AutoUpdateRequiresMatchingActiveAndInstalledPublisherOptInAndForwardGeneration()
    {
        using var signer = ECDsa.Create();
        var grant = new CatalogGrant(1,Protocol.Digest("catalog"),ManagedEnvironment.AdapterHash,3,new(Protocol.Digest("upgrade"),4096));
        var approval = CatalogTrust.Sign(signer,grant);
        string publisher = Protocol.Hash(approval.PublicKey);
        string? Check(string? requested,bool auto = true) =>
            CatalogTrust.UpdateBlocker(root.FullName,grant,Protocol.Digest("old"),requested,auto);
        Assert.Equal("UPDATE_NOT_AUTHORIZED",Check(null));
        Assert.Equal("UPDATE_NOT_AUTHORIZED",Check(publisher,false));
        Assert.Equal("UPDATE_PROFILE_MISSING",Check(publisher));
        File.WriteAllText(FileAt("agent.json"), Protocol.Encode(new[]{"--trust-catalog",grant.Catalog}));
        Assert.Equal("UPDATE_NOT_AUTHORIZED",Check(publisher));
        File.WriteAllText(FileAt("agent.json"), Protocol.Encode(new[]{"--trust-publisher",publisher,"--auto-update"}));
        Assert.Null(Check(publisher));
        Assert.Equal("UPDATE_NOT_AUTHORIZED",Check(Protocol.Digest("other")));
        File.WriteAllText(FileAt("agent-generation"),"3");
        Assert.Equal("STALE_GENERATION",Check(publisher));
        File.WriteAllText(FileAt("agent-generation"),"2");
        Assert.Null(Check(publisher));
        Assert.Throws<InvalidDataException>(()=>CatalogTrust.Validate(approval with
            {Grant=grant with { Generation=4 }},publisher,grant.Catalog,grant.Adapter));
    }
}
