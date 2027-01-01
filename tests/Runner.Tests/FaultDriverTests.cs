using System.Text;
using System.Text.Json;
using Runner.Core;
using Runner.Multiplayer;
using Runner.Testing;
using SkiaSharp;

namespace Runner.Tests;

public sealed class FaultDriverTests : IDisposable
{
    private const string Run = "20261230-120000-1234abcd";
    private const string Url = "http://127.0.0.1:11422/1234abcd-chart.png";
    private static readonly string[] Refs = ["ci://" + new string('a', 32) + ".png", "ci://" + new string('b', 32) + ".png"];
    private static readonly string[] Hashes = [new string('c', 64), new string('d', 64)];
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("runner-fault-");

    private WireEvent[] Read(string kind, object body, string? url = null)
    {
        var row = new Dictionary<string, object> { ["endpoint"] = "B", ["session_id"] = Run, ["case_id"] = "R04",
            ["step"] = 1, ["generation"] = 1, ["seq"] = 5, ["monotonic_ns"] = 10L, ["type"] = kind };
        foreach (var item in JsonSerializer.SerializeToElement(body).EnumerateObject()) row.Add(item.Name, item.Value);
        string path = Path.Combine(root.FullName, "trace.jsonl");
        File.WriteAllText(path, JsonSerializer.Serialize(row) + "\n", new UTF8Encoding(false));
        return FaultCases.Trace(path, false, url);
    }

    [Fact]
    public void AllowsOnlyTheCurrentLocalHttpFixtureAndNeverPrivateChat()
    {
        string text = $"[[CICode,url={Url},name=Probe-1]]";
        Assert.Equal(text, Assert.Single(Read("CHAT_SENT", new { message = text }, Url)).Text("message"));
        Assert.Throws<InvalidDataException>(() => Read("CHAT_SENT", new { message = text }, Url + "x"));
        Assert.Throws<InvalidDataException>(() => Read("SUGGEST", new { message = "file:///private.png" }));
        Assert.Throws<InvalidDataException>(() => Read("CHAT_SENT", new { message = "ci-draft://private" }));
        Assert.Throws<InvalidDataException>(() => Read("COLD", new { @ref = "http://remote.invalid/image.png" }));
    }

    [Fact]
    public void TextureBudgetAndTextureIdentifierHaveDifferentWireTypes()
    {
        string marker = Protocol.Hash(Encoding.UTF8.GetBytes(Run));
        const string id = "minecraft:dynamic/chatimage/chatimage_1";
        var blocked = Read("WRITE_BLOCKED", new { memory = 0, texture = 0, disk = 64, marker });
        Assert.Equal(0, Assert.Single(blocked).Number("texture"));
        var preview = Read("PREVIEW", new { @ref = Refs[0], texture = id });
        Assert.Equal(id, Assert.Single(preview).Text("texture"));
        Assert.Throws<InvalidDataException>(() => Read("WRITE_BLOCKED", new { memory = 0, texture = "0", disk = 64, marker }));
        Assert.Throws<InvalidDataException>(() => Read("PREVIEW", new { @ref = Refs[0], texture = 0 }));
    }

    [Fact]
    public void StaticPngNoticeStillRequiresCompletePixelsAndTheObservedDigest()
    {
        using var image = new SKBitmap(854, 480);
        image.Erase(new SKColor(75, 105, 220));
        for (int i = 0; i < 256; i++) image.SetPixel(i, 10, new SKColor((byte)i, 120, 75));
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        byte[] png = encoded.ToArray();
        MediaFrames.VerifyFaultNotice(png, Protocol.Hash(png));
        Assert.Throws<InvalidDataException>(() => MediaFrames.VerifyFaultNotice(png, Hashes[0]));
        var truncated = png[..^12];
        Assert.Throws<InvalidDataException>(() => MediaFrames.VerifyFaultNotice(truncated, Protocol.Hash(truncated)));
        var menu = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "boot", "boot.png"));
        Assert.Throws<InvalidDataException>(() => MediaFrames.VerifyFaultNotice(menu, Protocol.Hash(menu)));
    }

    [Fact]
    public void FaultMarkerMayNotContainAPathOrAdditionalFields()
    {
        var marker = Protocol.Hash(Encoding.UTF8.GetBytes(Run));
        Assert.Equal(marker, Assert.Single(Read("WRITE_RESTORED", new { original = false, marker })).Text("marker"));
        Assert.Throws<InvalidDataException>(() => Read("WRITE_RESTORED", new { original = false, marker, path = "private" }));
        Assert.Throws<InvalidDataException>(() => Read("WRITE_RESTORED", new { original = "false", marker }));
        Assert.Throws<InvalidDataException>(() => Read("WRITE_RESTORED", new { original = false, marker = "not-a-hash" }));
    }

    [Fact]
    public void RequiresBothLiveReferencesToExpireWithinTheControlledSweep()
    {
        JsonElement Expiry(long created = 100, long now = 1000, long after = 86401001, bool absent = true)
            => JsonSerializer.SerializeToElement(new { run = Run, ttl = 86400, before = now, after, entries = new[] {
                new { @ref = Refs[0], created, sha256 = Hashes[0], absent = true },
                new { @ref = Refs[1], created, sha256 = Hashes[1], absent }
            } });
        FaultCases.CheckExpiry(Expiry(), Run, Refs, Hashes);
        Assert.Throws<InvalidDataException>(() => FaultCases.CheckExpiry(Expiry(), "wrong", Refs, Hashes));
        Assert.Throws<InvalidDataException>(() => FaultCases.CheckExpiry(Expiry(), Run, Refs.Reverse().ToArray(), Hashes));
        Assert.Throws<InvalidDataException>(() => FaultCases.CheckExpiry(Expiry(absent: false), Run, Refs, Hashes));
        Assert.Throws<InvalidDataException>(() => FaultCases.CheckExpiry(Expiry(created: 2000), Run, Refs, Hashes));
        Assert.Throws<InvalidDataException>(() => FaultCases.CheckExpiry(Expiry(after: 1001), Run, Refs, Hashes));
        Assert.Throws<InvalidDataException>(() => FaultCases.CheckExpiry(Expiry(1, 86400001, 172800002), Run, Refs, Hashes));
    }

    public void Dispose() => root.Delete(true);
}
