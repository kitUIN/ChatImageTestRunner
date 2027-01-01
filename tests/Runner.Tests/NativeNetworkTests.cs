using System.Text.Json;
using System.Text.Json.Nodes;
using Runner.Core;
using Runner.Services.Compatibility;

namespace Runner.Tests;

public sealed class NativeNetworkTests : MatrixFixture
{
    private const string Id = "V33.network-full.V33";
    private const string Challenge = "0123456789abcdef0123456789abcdef";
    private static readonly string Fingerprint = new('b', 64);

    private MatrixPlan Resolve(string id) => MatrixRuntime.Resolve(new ManagedPlan(2,"native test",[id]), Csv, Manifest, default);

    [Fact]
    public void ExplicitSelectionLeavesLegacyAndHybridTicketsUnchanged()
    {
        var old = MatrixPlan.Load(Csv, Manifest, null, default);
        Assert.DoesNotContain(old.Items, i => i.Case == "network-full");
        var standard = Resolve("V33.network.V33");
        var expanded = Resolve(Id);
        Assert.Equal(["V33.mod-server", Id], expanded.Items.Select(x => x.Id));
        var network = expanded.Items[1];
        Assert.Equal(["N01", "N02", "N03", "N04", "N05", "N06", "R01"], network.Checks);
        Assert.Equal(["N01", "N02", "N03", "N04", "N05"], standard.Items[1].Checks);
        Assert.Equal(Protocol.Digest(standard.Items[1]),
            Protocol.Digest(network with { Id=standard.Items[1].Id, Case="network", Checks=standard.Items[1].Checks }));
        Assert.True(ManagedCatalog.SupportsNetwork(network));
        Assert.Throws<ArgumentException>(() => Resolve("V33A.network-full.V33"));
        Assert.Throws<ArgumentException>(() => Resolve("V33.network-full.V01"));
        Assert.Throws<ArgumentException>(() => Resolve("P03.network-full.V33"));
        Assert.NotNull(Resolve("V01.network-full.V01").Items.Last().Blocker);
    }

    private static JsonNode Receipt(MatrixItem item)
    {
        string[] keys = ["environment", "events", "exit", "frame", "verified-N06", "verified-R01", .. item.Checks];
        string[] assets = ["chart.png", "loop.gif", "chunks.gif"];
        static string Proof(string key) => key switch
        {
            "R01" or "verified-R01" => "second/verified.json",
            "frame" => "first/frame.png",
            "environment" or "events" or "exit" => key + ".json",
            _ => "first/verified.json"
        };
        var data = new
        {
            binding = new { item.Id, itemHash = Protocol.Digest(item), challenge = Challenge, fingerprint = Fingerprint },
            status = "PASS", item.JarHashes, item.Checks, item.Controls,
            evidence = keys.ToDictionary(key => key, key => new { file = Proof(key), sha256 = Protocol.Digest(Proof(key)) }),
            sessions = new[] { "N06", "R01" }.Select(through => new
            {
                through, world = Protocol.Digest(through), port = 4367, released = true, exitCode = 0,
                handshakesA = through == "N06" ? 1 : 3, handshakesB = 1, ownedChannels = 0,
                transfers = Enumerable.Range(0, through == "N06" ? 7 : 2).Select(i => new
                {
                    sender = i is >= 3 and <= 5 ? "B" : "A", receiver = i is >= 3 and <= 5 ? "A" : "B",
                    asset = through == "N06" && i < 6 ? assets[i % 3] : assets[2],
                    source = Protocol.Digest(through + i), cache = Protocol.Digest(through + i),
                    frames = 50, cycles = through == "N06" && i < 6 && i % 3 == 0 ? 0 : 2
                })
            })
        };
        return JsonSerializer.SerializeToNode(data, CompatPlan.Json)!;
    }

    [Fact]
    public void SeventhPublicationAndTwoReconnectsAreIndependentAndComplete()
    {
        var item = Resolve(Id).Items.Last();
        void Verify(JsonNode data) => MatrixDrivers.VerifyReceipt(item, Challenge,
            JsonSerializer.SerializeToUtf8Bytes(data), "PASS", Fingerprint);
        Verify(Receipt(item));
        void Reject(Action<JsonNode> mutate)
        {
            var data = Receipt(item);
            mutate(data);
            Assert.Throws<InvalidDataException>(() => Verify(data));
        }
        Reject(x => x["sessions"]![0]!["through"]="N05");
        Reject(x => x["sessions"]![0]!["transfers"]!.AsArray().RemoveAt(6));
        Reject(x => x["sessions"]![0]!["transfers"]![6]!["asset"]="loop.gif");
        Reject(x => x["sessions"]![0]!["transfers"]![6]!["sender"]="B");
        Reject(x => x["sessions"]![0]!["transfers"]![6]!["cycles"]=1);
        Reject(x => x["sessions"]![0]!["transfers"]![6]!["cache"]=new string('c',64));
        Reject(x => x["sessions"]![1]!["world"]=x["sessions"]![0]!["world"]!.DeepClone());
        Reject(x => x["sessions"]![1]!["handshakesA"]=2);
        Reject(x => x["sessions"]![1]!["ownedChannels"]=1);
        Reject(x => x["sessions"]![1]!["transfers"]![0]=x["sessions"]![0]!["transfers"]![6]!.DeepClone());
        Reject(x => x["evidence"]!["R01"]=x["evidence"]!["N06"]!.DeepClone());
        Reject(x => x["sessions"]!.AsArray().RemoveAt(1));
    }
}
