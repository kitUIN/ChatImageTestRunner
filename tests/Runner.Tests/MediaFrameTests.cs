using System.Text;
using Runner.Testing;
using SkiaSharp;

namespace Runner.Tests;

// Synthetic captures test the verifier. They never serve as results for an actual game run.
public sealed class MediaFrameTests : IDisposable
{
    private const string Run = "20261229-154743-2e1651ca";
    private const string Tag = "2e1651ca";
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("RunnerMedia-");
    private string Dir => Directory.CreateDirectory(Path.Combine(root.FullName, Run)).FullName;
    private string Raw(string name) => Path.Combine(Dir, name);
    private string Proof(string name) => Path.Combine(Dir, "proof", name);
    private long time;
    public void Dispose() => root.Delete(true);

    [Theory]
    [InlineData("chart.png", "8f5a2ac8")]
    [InlineData("loop.gif", "481ae5db")]
    [InlineData("chunks.gif", "c42fdae2")]
    public void MatchesReferenceMarkersAndReplaysNetworkPreview(string asset, string marker)
    {
        Assert.Equal(marker, MediaFrames.Marker(Tag, "A", "chat-commands", 1, asset));
        byte[] source = MediaFrames.Generate(Tag, "B", "N05", 4, asset);
        if (asset == "chunks.gif") Assert.True(source.Length > 49152);
        Simulate(asset, source);
        var readings = MediaFrames.Verify(Dir, source, Tag, "B", "N05", 4, asset);
        Assert.Equal((1L, 300000000L, time), readings);
        Assert.Throws<InvalidDataException>(() => MediaFrames.Verify(Dir, source, Tag, "A", "N05", 4, asset));
        var corrupt = source.ToArray();
        corrupt[^2] ^= 1;
        Assert.Throws<InvalidDataException>(() => MediaFrames.Verify(Dir, corrupt, Tag, "B", "N05", 4, asset));
        string csv = File.ReadAllText(Raw("frames.csv"));
        foreach (string bad in new[] { csv.Replace("300000000,1,", "0,1,"), csv.Replace("away,", "absent,"),
                     csv.Replace(",427,240,0,0", ",427,240,90,200"), csv.Replace(",854,480,", ",855,480,"),
                     csv.Replace("return,", "../return,"), csv + csv })
        {
            File.WriteAllText(Raw("frames.csv"), bad);
            Assert.Throws<InvalidDataException>(() => MediaFrames.Verify(Dir, source, Tag, "B", "N05", 4, asset));
        }
        File.WriteAllText(Raw("frames.csv"), csv);
        string prefix = asset == "chart.png" ? "" : asset == "loop.gif" ? "gif-" : "chunks-";
        File.Copy(Raw(prefix + "return.png"), Raw(prefix + "away.png"), true);
        Assert.Throws<InvalidDataException>(() => MediaFrames.Verify(Dir, source, Tag, "B", "N05", 4, asset));
    }

    [Theory]
    [InlineData("gap")]
    [InlineData("repeated")]
    [InlineData("stall")]
    [InlineData("short")]
    [InlineData("missing")]
    [InlineData("mixed")]
    public void RequiresTwoFullCyclesWithTailAndNoStall(string fault)
    {
        var source = MediaFrames.Generate(Tag, "A", "R01", 1, "chunks.gif");
        Simulate("chunks.gif", source, fault);
        if (fault == "missing") File.Delete(Raw("chunks-008.png"));
        if (fault == "mixed")
        {
            var other = MediaFrames.Generate(Tag, "A", "R01", 2, "chunks.gif");
            using var codec = SKCodec.Create(new MemoryStream(other));
            using var image = Frame(codec, 6);
            Save("chunks-006", image);
        }
        Assert.Throws<InvalidDataException>(() => MediaFrames.Verify(Dir, source, Tag, "A", "R01", 1, "chunks.gif"));
    }

    [Theory]
    [InlineData("media")]
    [InlineData("gif")]
    [InlineData("commands")]
    [InlineData("chat-commands")]
    public async Task FullClientReplayRequiresCommandOrderChatResetAndAllCaptures(string driver)
    {
        string[] cases = driver == "gif" ? ["media", "gif"] : driver.Split('-');
        string sha = new('b', 64);
        await using var inputs = await ClientCases.PrepareAsync(Dir, cases, default);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "boot", "boot.png"), Raw("boot.png"));
        var log = new StringBuilder();
        void Step(string step) => log.AppendLine($"CHATIMAGE_TEST {Run} {step}");
        log.AppendLine($"CHATIMAGE_RELEASE {Run} {sha} 1.20.1 47.4.32 17");
        log.AppendLine($"CHATIMAGE_BOOT {Run} rendered");
        Step("stage 1");
        Step("stage 16");
        log.AppendLine($"CHATIMAGE_WORLD {Run} editable");
        Step("stage 2");
        log.AppendLine($"[CHAT] <ChatImageTest> chatimage-check-{Run}");
        log.AppendLine($"CHATIMAGE_CHAT {Run} editable sent=1 uploads=0");
        log.AppendLine("[CHAT] /chatimage help /chatimage send <name> <url> /chatimage url <url> /chatimage reload");
        Step("stage 3");
        string[] files = ["world", "chat", "selection", "long-command", "settings", "settings-edited", "reloaded"];
        for (int i = 0; i < files.Length; i++)
        {
            using var image = Background(i + 1);
            Save(files[i], image);
        }

        foreach (string name in new[] { "chart.png", "loop.gif", "chunks.gif" })
        {
            bool command = cases.Contains("commands") && name != "chunks.gif";
            bool chart = name == "chart.png";
            string box = chart ? "5 6 120 60 427 240" : "5 6 64 48 427 240";
            string stage = chart ? "4" : "8";
            if (command) log.AppendLine($"CHATIMAGE_COMMAND {Run} {(chart ? "send Demo" : "url")}");
            Step("stage " + stage);
            string code = $"url={inputs.Url}{name}";
            if (!command) code += ",name=" + name;
            else if (chart) code = "name=Demo," + code;
            log.AppendLine($"[CHAT] <ChatImageTest> [[CICode,{code}]]");
            log.AppendLine($"CHATIMAGE_BOX {stage} {box}");
            Step("stage 5");
            Step("stage 6");
            log.AppendLine($"CHATIMAGE_BOX 6 {box}");
            Step(name == "chunks.gif" ? "stage 9" : "stage 7");
            Simulate(name, File.ReadAllBytes(Raw($"{Tag}-{name}")));
        }
        if (driver == "chat-commands")
        {
            log.AppendLine($"CHATIMAGE_RESET {Run} commands complete, input clean");
            Step("stage 10");
            Step("nested nsfw reflow history tooltip passed");
            for (int i = 11; i <= 15; i++) Step("stage " + i);
            Step("selection draft settings passed");
        }
        Step("complete");
        string logName = $"smoke-{driver}.log";
        File.WriteAllText(Raw(logName), log.ToString());
        ClientCases.Collect(Dir, cases);
        ClientCases.Verify(Dir, sha, cases);
        if (driver is "gif" or "chat-commands")
        {
            // Change just one sample interval. All pixels, the hit, and the end of the pass stay intact.
            string path = Proof("frames.csv");
            string[] rows = File.ReadAllLines(path);
            string[] altered = rows.ToArray();
            int index = Array.FindIndex(rows, r => r.StartsWith("gif-005,"));
            var fields = rows[index].Split(',');
            fields[1] = (long.Parse(fields[1]) + 38_471_300).ToString();
            altered[index] = string.Join(',', fields);
            File.WriteAllLines(path, altered);
            var error = Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, sha, cases));
            Assert.Contains("gif-004 → gif-005", error.Message);
            Assert.Contains("338.4713 ms", error.Message);
            Assert.Contains("阈值 300 ms", error.Message);
            ClientCases.VerifyCase(Dir, sha, cases, driver == "gif" ? "media" : "chat");
            Assert.Throws<InvalidDataException>(() =>
                ClientCases.VerifyCase(Dir, sha, cases, driver == "gif" ? "gif" : "commands"));
            File.WriteAllLines(path, rows);
        }
        string original = File.ReadAllText(Proof(logName));
        string wrong = driver switch
        {
            "chat-commands" => original.Replace("CHATIMAGE_RESET", "CHATIMAGE_WORLD"),
            "commands" => original.Replace("send Demo", "url"),
            _ => original.Replace("5 6 120 60", "4 6 120 60")
        };
        File.WriteAllText(Proof(logName), wrong);
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, sha, cases));
        File.WriteAllText(Proof(logName), original);
        File.Delete(Proof("gif-004.png"));
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, sha, cases));
        foreach (var id in cases)
            Assert.Throws<InvalidDataException>(() => ClientCases.VerifyCase(Dir, sha, cases, id));
    }

    private void Simulate(string asset, byte[] source, string? fault = null)
    {
        bool chart = asset == "chart.png";
        string prefix = chart ? "" : asset == "loop.gif" ? "gif-" : "chunks-";
        using var codec = SKCodec.Create(new MemoryStream(source));
        int count = chart ? 1 : asset == "loop.gif" ? 4 : 16;
        int length = chart ? 1 : 2 * count + (fault == "short" ? 1 : 7);
        if (!chart)
        {
            Assert.Equal(count, codec.FrameCount);
            Assert.All(codec.FrameInfo, f => Assert.Equal(300, f.Duration));
        }
        long hit = time + 1;
        using var csv = File.AppendText(Raw("frames.csv"));
        for (int i = 0; i < length + 2; i++)
        {
            bool away = i == length, back = i == length + 1;
            string name = prefix + (away ? "away" : back ? "return" : chart ? "chart" : $"{i:D3}");
            if (back) hit = time + 1;
            time += fault == "gap" && i == 5 ? 400000000 : 300000000;
            string size = chart ? "120,60" : "64,48";
            string pointer = away ? "0,0" : "90,200";
            csv.WriteLine($"{name},{time},{hit},854,480,2.000000,5,6,{size},427,240,{pointer}");
            int index = fault switch { "repeated" => i % 4, "stall" when i >= 32 => 0, _ => i % count };
            using var frame = Frame(codec, index);
            if (i > 0 && i < length) Save(name, frame);
            else
            {
                using var screen = Background(0);
                using var canvas = new SKCanvas(screen);
                if (!away) canvas.DrawBitmap(frame, 10, 12);
                Save(name, screen);
            }
        }
    }

    private static SKBitmap Frame(SKCodec codec, int index)
    {
        var bitmap = new SKBitmap(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(bitmap.Info, bitmap.GetPixels(), new SKCodecOptions(index)));
        return bitmap;
    }

    private static SKBitmap Background(int value)
    {
        var bitmap = new SKBitmap(854, 480);
        bitmap.Erase(new SKColor(18, 3, 16));
        bitmap.SetPixel(0, 0, new SKColor(100, 100, (byte)value));
        return bitmap;
    }

    private void Save(string name, SKBitmap image)
    {
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(Raw(name + ".png"), data.ToArray());
    }
}
