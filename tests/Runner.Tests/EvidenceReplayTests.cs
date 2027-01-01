using System.Buffers.Binary;
using System.IO.Hashing;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Runner.Testing;
using SkiaSharp;

namespace Runner.Tests;

public sealed class EvidenceReplayTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "boot");
    private static readonly JsonElement Baseline = JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllBytes(Path.Combine(Folder, "baseline.json")));
    private static readonly string Run = Field("session_id");
    private static readonly string Release = Field("sha256");
    private static readonly string Log = File.ReadAllText(Path.Combine(Folder, "smoke-boot.log")).ReplaceLineEndings("\n");
    private static readonly byte[] Frame = File.ReadAllBytes(Path.Combine(Folder, "boot.png"));

    private static string Field(string name) => Baseline.GetProperty(name).GetString()!;
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static void RejectFrame(byte[] bytes) =>
        Assert.Throws<InvalidDataException>(() => BootEvidence.Verify(Run, Release, 0, Log, bytes));

    [Fact]
    public void ReplaysOriginalForgeBootReport()
    {
        Assert.Equal("20261229-154622-eb287be2", Run);
        Assert.Equal("boot", Field("case_id"));
        Assert.Equal("PASS", Field("status"));
        Assert.Equal(Field("frame_sha256"), Hash(Frame));
        Assert.Equal(Field("extracted_log_sha256"), Hash(Encoding.UTF8.GetBytes(Log)));
        BootEvidence.Verify(Run, Release, Baseline.GetProperty("exit_code").GetInt32(), Log, Frame);
    }

    [Fact]
    public void ExtractsOnlyDriverRecords()
    {
        var raw = "java --accessToken secret\r\n[CHAT] <someone> private\r\n" +
                  "CHATIMAGE_PATH C:\\Users\\someone\\game\r\n" + Log.ReplaceLineEndings("\r\n");
        Assert.Equal(Log, BootEvidence.ExtractLog(raw));
        Assert.Equal(Log, BootEvidence.ExtractLog(Log));
        BootEvidence.Verify(Run, Release, 0, raw, Frame);
    }

    [Fact]
    public void RejectsMissingFrame() => RejectFrame([]);

    [Fact]
    public void RejectsWrongReleaseDigest() =>
        Assert.Throws<InvalidDataException>(() => BootEvidence.Verify(Run, new string('0', 64), 0, Log, Frame));

    [Fact]
    public void RejectsAbnormalExit() =>
        Assert.Throws<InvalidDataException>(() => BootEvidence.Verify(Run, Release, 1, Log, Frame));

    [Theory]
    [InlineData("1.20.1", "1.20.2")]
    [InlineData("47.4.32", "47.4.31")]
    [InlineData(" 17\n", " 21\n")]
    [InlineData("eb287be2", "eb287be3")]
    [InlineData("rendered", "partial")]
    [InlineData("complete", "failed")]
    public void RejectsMismatchedRuntimeOrStep(string original, string replacement) =>
        Assert.Throws<InvalidDataException>(() =>
            BootEvidence.Verify(Run, Release, 0, Log.Replace(original, replacement), Frame));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void RequiresEachRecordExactlyOnce(int index)
    {
        var record = Log.Split('\n')[index] + "\n";
        Assert.Throws<InvalidDataException>(() => BootEvidence.Verify(Run, Release, 0, Log + record, Frame));
        Assert.Throws<InvalidDataException>(() => BootEvidence.Verify(Run, Release, 0, Log.Replace(record, ""), Frame));
    }

    [Fact]
    public void RequiresCompletionAfterRendering()
    {
        var lines = Log.Split('\n');
        var reordered = string.Join('\n', lines[0], lines[2], lines[1]);
        Assert.Throws<InvalidDataException>(() => BootEvidence.Verify(Run, Release, 0, reordered, Frame));
    }

    [Fact]
    public void RejectsDuplicateReleaseMarkerInsideAnUntrustedLine()
    {
        var raw = Log + "[CHAT] <private> " + Log.Split('\n')[0];
        var extracted = BootEvidence.ExtractLog(raw);
        Assert.DoesNotContain("private", extracted);
        Assert.Throws<InvalidDataException>(() => BootEvidence.Verify(Run, Release, 0, extracted, Frame));
    }

    [Fact]
    public void RejectsExcessiveDriverOutput() =>
        Assert.Throws<InvalidDataException>(() => BootEvidence.ExtractLog(string.Concat(Enumerable.Repeat(Log, 300))));

    [Theory]
    [InlineData("WORLD", "editable")]
    [InlineData("CHAT", "editable sent=1 uploads=0")]
    [InlineData("TEST", "failed")]
    [InlineData("BOOT", "private text")]
    public void RedactionCannotHideOtherStepsOrFailure(string marker, string detail)
    {
        var extracted = BootEvidence.ExtractLog(Log + $"CHATIMAGE_{marker} {Run} {detail}");
        Assert.DoesNotContain("private text", extracted);
        Assert.Throws<InvalidDataException>(() => BootEvidence.Verify(Run, Release, 0, extracted, Frame));
    }

    [Fact]
    public void RejectsDamagedOrOversizedPng()
    {
        RejectFrame(Frame[..^1]);
        RejectFrame([.. Frame, 0]);
        RejectFrame(new byte[2 * 1024 * 1024 + 1]);
        var corrupt = Frame.ToArray();
        corrupt[100] ^= 1;
        RejectFrame(corrupt);
    }

    [Theory]
    [InlineData(41)] // zlib header
    [InlineData(-17)] // last byte of the zlib checksum
    public void RejectsBadDeflateStreamEvenWithValidChunkCrc(int offset)
    {
        // The Minecraft screenshot contains IHDR, a single IDAT and IEND.
        var corrupt = Frame.ToArray();
        corrupt[offset < 0 ? corrupt.Length + offset : offset] ^= 1;
        FixCrc(corrupt.AsSpan(33, corrupt.Length - 33 - 12));
        RejectFrame(corrupt);
    }

    [Theory]
    [InlineData(639, 480)]
    [InlineData(854, 479)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void RejectsInvalidDimensionsBeforeDecode(int width, int height)
    {
        var bytes = Frame.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
        FixCrc(bytes.AsSpan(8, 25));
        RejectFrame(bytes);
    }

    [Fact]
    public void RejectsAnimationControlChunk()
    {
        var control = new byte[20];
        BinaryPrimitives.WriteInt32BigEndian(control, 8);
        "acTL"u8.CopyTo(control.AsSpan(4));
        BinaryPrimitives.WriteInt32BigEndian(control.AsSpan(8), 2);
        FixCrc(control);
        RejectFrame([.. Frame[..33], .. control, .. Frame[33..]]);
    }

    private static void FixCrc(Span<byte> chunk) =>
        BinaryPrimitives.WriteUInt32BigEndian(chunk[^4..], Crc32.HashToUInt32(chunk[4..^4]));

    private static byte[] Encode(SKBitmap bitmap)
    {
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    [Fact]
    public void RejectsTransparentBlankAndNonMenuFrames()
    {
        using var bitmap = new SKBitmap(854, 480);
        bitmap.Erase(SKColors.Transparent);
        RejectFrame(Encode(bitmap));
        bitmap.Erase(SKColors.Gray);
        RejectFrame(Encode(bitmap));
        bitmap.SetPixel(5, 5, SKColors.Blue);
        RejectFrame(Encode(bitmap));
    }

    [Fact]
    public void AllowsOneHoveredButtonAndRequiresEightDarkEdges()
    {
        using var bitmap = SKBitmap.Decode(Frame);
        foreach (var x in new[] { 247, 297, 557, 607 })
        {
            bitmap.SetPixel(x, 217, SKColors.White);
            bitmap.SetPixel(x, 255, SKColors.White);
        }
        BootEvidence.Verify(Run, Release, 0, Log, Encode(bitmap));
        bitmap.SetPixel(247, 265, SKColors.White);
        RejectFrame(Encode(bitmap));
    }

    [Fact]
    public void RejectsIncorrectButtonInterior()
    {
        using var bitmap = SKBitmap.Decode(Frame);
        bitmap.SetPixel(247, 227, new SKColor(200, 100, 100));
        RejectFrame(Encode(bitmap));
    }
}
