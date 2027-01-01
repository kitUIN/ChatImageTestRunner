using System.Net;
using System.Text.Json;
using Runner.Testing;
using SkiaSharp;

namespace Runner.Tests;

public sealed class ClientCaseTests : IDisposable
{
    private const string Run = "20261229-154743-2e1651ca";
    private const string Tag = "2e1651ca";
    private const string Texture = "minecraft:dynamic/chatimage/chatimage_";
    private const string Box = "97 173 120 60 427 240";
    private static readonly string Sha = new('a', 64);
    private static readonly string Release = $"CHATIMAGE_RELEASE {Run} {Sha} 1.20.1 47.4.32 17";
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("RunnerClient-");
    private string Dir => Directory.CreateDirectory(Path.Combine(root.FullName, Run)).FullName;
    private string Raw(string file) => Path.Combine(Dir, file);
    private string Proof(string file) => Path.Combine(Dir, "proof", file);
    private static HttpClient Client() => new(new HttpClientHandler { UseProxy = false });
    public void Dispose() => root.Delete(true);

    [Fact]
    public void ChoosesCompatibleDriver()
    {
        Assert.Equal("chat-commands", ClientCases.DriverCase(["boot", "world", "chat", "commands"]));
        Assert.Equal("commands", ClientCases.DriverCase(["world", "commands"]));
        Assert.Equal("gif", ClientCases.DriverCase(["media", "gif"]));
        foreach (string[] group in new string[][] { [], ["boot", "boot"], ["unknown"], ["chat", "media"],
                     ["attachment", "history"], ["world", "gif"] })
            Assert.Throws<InvalidDataException>(() => ClientCases.DriverCase(group));
    }

    [Fact]
    public async Task LoopbackServerExposesOnlyCurrentMediaFiles()
    {
        await using var inputs = await ClientCases.PrepareAsync(Dir, ["chat", "commands"], default);
        using var http = Client();
        Assert.StartsWith("http://127.0.0.1:", inputs.Url);
        Assert.EndsWith("/2e1651ca-", inputs.Url);
        foreach (var name in new[] { "chart.png", "loop.gif", "chunks.gif" })
        {
            using var response = await http.GetAsync(inputs.Url + name + "?case=test");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl!.NoStore);
            Assert.Equal(File.ReadAllBytes(Raw(Tag + "-" + name)), await response.Content.ReadAsByteArrayAsync());
            using var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, inputs.Url + name));
            Assert.Equal(response.Content.Headers.ContentLength, head.Content.Headers.ContentLength);
            Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        }
        using var missing = await http.GetAsync(new Uri(new Uri(inputs.Url), "/fixtures.json"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task CancellationStopsFixtureSetup()
    {
        using var ct = new CancellationTokenSource();
        ct.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ClientCases.PrepareAsync(Dir, ["gif"], ct.Token));
        Assert.Empty(Directory.GetFiles(Dir));
    }

    [Fact]
    public void CollectsOnlyProofAndBindsPlanReleaseAndRuntime()
    {
        string[] cases = ["boot", "world"];
        const string log = "smoke-world.log";
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "boot", "boot.png"), Raw("boot.png"));
        Screen("world", null, 1);
        File.WriteAllText(Raw(log), $"""
            --accessToken secret C:\Users\private
            [CHAT] <other> private
            {Release}
            CHATIMAGE_BOOT {Run} rendered
            CHATIMAGE_TEST {Run} stage 1
            CHATIMAGE_TEST {Run} stage 16
            CHATIMAGE_WORLD {Run} editable
            CHATIMAGE_TEST {Run} complete
            """);
        ClientCases.Collect(Dir, cases);
        File.Delete(Raw("boot.png"));
        File.Delete(Raw(log));
        var safe = File.ReadAllText(Proof(log));
        Assert.DoesNotContain("private", safe);
        Assert.DoesNotContain("secret", safe);
        ClientCases.Verify(Dir, Sha, cases);
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, new string('b', 64), cases));
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, ["world"]));
        Assert.Throws<InvalidDataException>(() => ClientCases.VerifyCase(Dir, Sha, cases, "chat"));
        foreach (string corrupt in new[] { safe.Replace("47.4.32", "47.4.34"), safe.Replace(Tag, "12345678"),
                     safe.Replace("stage 16", "stage 2"), safe + Release, safe.Replace("complete", "failed") })
        {
            File.WriteAllText(Proof(log), corrupt);
            Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, cases));
        }
        File.WriteAllText(Proof(log), safe.Replace("CHATIMAGE_TEST", $"CHATIMAGE_BOOT {Run} rendered\nCHATIMAGE_TEST"));
        Assert.Throws<InvalidDataException>(() => ClientCases.VerifyCase(Dir, Sha, cases, "boot"));
        File.WriteAllText(Proof(log), safe);
        File.Copy(Proof("boot.png"), Proof("world.png"), true);
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, cases));
        File.Delete(Proof("world.png"));
        Assert.Throws<InvalidDataException>(() => ClientCases.VerifyCase(Dir, Sha, cases, "world"));
        ClientCases.VerifyCase(Dir, Sha, cases, "boot");
    }

    private const string ChatLog = "smoke-chat.log";
    private const string BookEvent = $"CHATIMAGE_TEST {Run} tellraw book show_text confirmation passed";
    private static readonly string[] BookFrames = ["tellraw", "book-hover", "book-confirm", "book-text"];

    private void CollectChat(bool bookEvents, bool bookImages, string? probe = null)
    {
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "boot", "boot.png"), Raw("boot.png"));
        string[] frames = ["world", "chat", "selection", "long-command", "settings", "settings-edited", "reloaded"];
        byte id = 1;
        foreach (var frame in frames) Screen(frame, null, id++);
        if (bookImages)
            foreach (var frame in BookFrames) Screen(frame, null, id++);

        var lines = new List<string>
        {
            Release,
            $"CHATIMAGE_BOOT {Run} rendered",
            $"CHATIMAGE_TEST {Run} stage 1",
            $"CHATIMAGE_TEST {Run} stage 16",
            $"CHATIMAGE_WORLD {Run} editable",
            $"CHATIMAGE_TEST {Run} stage 2",
            $"[CHAT] <ChatImageTest> chatimage-check-{Run}",
            $"CHATIMAGE_CHAT {Run} editable sent=1 uploads=0",
            "[CHAT] /chatimage help /chatimage send <name> <url> /chatimage url <url> /chatimage reload",
            $"CHATIMAGE_TEST {Run} stage 3",
            $"CHATIMAGE_TEST {Run} stage 10",
            $"CHATIMAGE_TEST {Run} nested nsfw reflow history tooltip passed"
        };
        if (probe != null) lines.Insert(lines.Count - 1, probe);
        for (int n = 11; n <= 15; n++) lines.Add($"CHATIMAGE_TEST {Run} stage {n}");
        lines.Add($"CHATIMAGE_TEST {Run} selection draft settings passed");
        if (bookEvents)
        {
            for (int n = 17; n <= 20; n++) lines.Add($"CHATIMAGE_TEST {Run} stage {n}");
            lines.Add("[CHAT] <other> private book content");
            lines.Add(BookEvent);
        }
        lines.Add($"CHATIMAGE_TEST {Run} complete");
        File.WriteAllLines(Raw(ChatLog), lines);
        ClientCases.Collect(Dir, ["chat"]);
    }

    private const string Filtered = "[CHAT] [[CICode,url=ci://0123456789abcdef0123456789abcdef gif,name=loop,nsfw=true]]";

    [Fact]
    public void ExactFilteredAttachmentIsAnOptionalProbeOnlyAtLayoutStage()
    {
        CollectChat(false, false, "[System] " + Filtered);
        string log = File.ReadAllText(Proof(ChatLog));
        Assert.DoesNotContain("ci://", log);
        Assert.Contains("CHATIMAGE_FILTERED_REF", log);
        ClientCases.Verify(Dir, Sha, ["chat"]);
        File.WriteAllText(Proof(ChatLog), log.Replace("CHATIMAGE_FILTERED_REF", "CHATIMAGE_FILTERED_REF\nCHATIMAGE_FILTERED_REF"));
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, ["chat"]));
        File.WriteAllText(Proof(ChatLog), log.Replace("CHATIMAGE_FILTERED_REF\n", "")
            .Replace($"CHATIMAGE_TEST {Run} stage 1\n", $"CHATIMAGE_TEST {Run} stage 1\nCHATIMAGE_FILTERED_REF\n"));
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, ["chat"]));
    }

    [Theory]
    [InlineData(Filtered + " private")]
    [InlineData("[CHAT] <private> [[CICode,url=ci://0123456789abcdef0123456789abcdef gif,name=loop,nsfw=true]]")]
    [InlineData("[CHAT] [[CICode,url=ci://abcdef0123456789abcdef0123456789 gif,name=private,nsfw=true]]")]
    [InlineData("CHATIMAGE_PRIVATE private")]
    public void UnknownEvidenceIdentifiesTheLocalLineAndStageWithoutLeakingChat(string probe)
    {
        CollectChat(false, false, probe);
        var log = File.ReadAllText(Proof(ChatLog));
        Assert.DoesNotContain("private", log);
        Assert.DoesNotContain("ci://", log);
        var failure = Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, ["chat"]));
        Assert.DoesNotContain("private", failure.Message);
        Assert.Contains("阶段 10", failure.Message);
        Assert.Contains("第 12 行", failure.Message);
    }

    [Fact]
    public void OldChatEvidenceIsValidOnlyWhenTheDriverDoesNotRequireBookChecks()
    {
        CollectChat(bookEvents: false, bookImages: false);
        ClientCases.Verify(Dir, Sha, ["chat"]);
        ClientCases.VerifyCase(Dir, Sha, ["chat"], "chat");
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, ["chat"], requireBookChecks: true));
        Assert.Throws<InvalidDataException>(() => ClientCases.VerifyCase(Dir, Sha, ["chat"], "chat", requireBookChecks: true));
    }

    [Fact]
    public void CollectsBookFramesAndOnlyTheApprovedEventFromChat()
    {
        CollectChat(bookEvents: true, bookImages: true);
        var log = File.ReadAllText(Proof(ChatLog));
        Assert.Contains(BookEvent, log);
        Assert.DoesNotContain("private book content", log);
        Assert.DoesNotContain("INVALID", log);
        foreach (var frame in BookFrames)
            Assert.Equal(File.ReadAllBytes(Raw(frame + ".png")), File.ReadAllBytes(Proof(frame + ".png")));
        ClientCases.Verify(Dir, Sha, ["chat"]);
        ClientCases.Verify(Dir, Sha, ["chat"], requireBookChecks: true);
        ClientCases.VerifyCase(Dir, Sha, ["chat"], "chat", requireBookChecks: true);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void CannotDowngradePartialBookEvidenceToLegacyChat(bool events, bool images)
    {
        CollectChat(events, images);
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, ["chat"]));
    }

    [Theory]
    [InlineData("tellraw")]
    [InlineData("book-hover")]
    [InlineData("book-confirm")]
    [InlineData("book-text")]
    public void EachBookFrameMustExistAndBeDistinct(string frame)
    {
        CollectChat(bookEvents: true, bookImages: true);
        string path = Proof(frame + ".png");
        File.Delete(path);
        Assert.Throws<InvalidDataException>(() => ClientCases.VerifyCase(Dir, Sha, ["chat"], "chat"));
        File.Copy(Proof(frame == "tellraw" ? "book-hover.png" : "tellraw.png"), path);
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, ["chat"], requireBookChecks: true));
    }

    [Fact]
    public void RejectsIncompleteUnorderedOrForeignBookEvents()
    {
        CollectChat(bookEvents: true, bookImages: true);
        string log = Proof(ChatLog);
        string original = File.ReadAllText(log);
        string Stage(int n) => $"CHATIMAGE_TEST {Run} stage {n}\n";
        foreach (var corrupt in new[]
        {
            original.Replace(BookEvent + "\n", ""),
            original.Replace(Stage(19), ""),
            original.Replace(Stage(17) + Stage(18), Stage(18) + Stage(17)),
            original.Replace(BookEvent, BookEvent + "\n" + BookEvent),
            original.Replace(BookEvent, BookEvent.Replace(Tag, "12345678")),
            original.Replace(BookEvent, BookEvent.Replace("passed", "failed"))
        })
        {
            Assert.NotEqual(original, corrupt);
            File.WriteAllText(log, corrupt);
            Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, ["chat"]));
        }
    }

    private void Screen(string name, byte[]? png, byte id)
    {
        using var bitmap = new SKBitmap(854, 480);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(18, 3, 16));
        using var paint = new SKPaint { Color = new SKColor(1, id, 245) };
        canvas.DrawRect(0, 0, 8, 8, paint);
        if (png != null)
        {
            using var image = SKBitmap.Decode(png);
            canvas.DrawBitmap(image, new SKRect(194, 346, 434, 466));
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(Raw(name + ".png"), data.ToArray());
    }

    [Fact]
    public async Task HistoryRequiresEvictionAndOnlyOneGetEach()
    {
        string[] cases = ["history"];
        await using var input = await ClientCases.PrepareAsync(Dir, cases, default);
        using var http = Client();
        var first = await http.GetByteArrayAsync(input.Url + "A.png");
        var second = await http.GetByteArrayAsync(input.Url + "B.png");
        Screen("first", first, 1);
        Screen("second", second, 2);
        Screen("restored", first, 3);
        File.WriteAllText(Raw("smoke-history.log"), $"""
            {Release}
            HISTORY_CONFIG texture=0 memory=0 disk=8
            HISTORY_STAGE {Run} WORLD
            HISTORY_STAGE {Run} FIRST
            [CHAT] <ChatImageTest> [[CICode,url={input.Url}A.png,name=History-A]]
            HISTORY_FRAME first {Texture}1 49 false 1 {Box}
            HISTORY_STAGE {Run} SECOND
            [CHAT] <ChatImageTest> [[CICode,url={input.Url}B.png,name=History-B]]
            HISTORY_FRAME second {Texture}2 50 true 2 {Box}
            HISTORY_STAGE {Run} RETURN
            HISTORY_FRAME restored {Texture}3 49 true 2 {Box}
            HISTORY_END {Run} complete
            """);
        ClientCases.Collect(Dir, cases);
        ClientCases.Verify(Dir, Sha, cases);
        string log = Proof("smoke-history.log");
        string original = File.ReadAllText(log);
        File.WriteAllText(log, original.Replace("true 2", "false 2"));
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, cases));
        File.WriteAllText(log, original);
        using var repeated = await http.GetAsync(input.Url + "A.png");
        Assert.Equal(HttpStatusCode.Gone, repeated.StatusCode);
        File.Copy(Raw("requests.json"), Proof("requests.json"), true);
        Assert.Equal(["A", "B", "repeated-or-unexpected"], JsonSerializer.Deserialize<string[]>(File.ReadAllText(Proof("requests.json")))!);
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, cases));
    }

    [Fact]
    public async Task AttachmentRequiresBothTransfersAndOpaqueEcho()
    {
        string[] cases = ["attachment"];
        await using var input = await ClientCases.PrepareAsync(Dir, cases, default);
        Assert.Empty(input.Url);
        var path = Raw($"input {Tag}, upload.png");
        var bytes = File.ReadAllBytes(path);
        Assert.True(bytes.Length > 30000);
        File.Move(path, Raw("preserved-source.png"));
        Screen("uploaded", bytes, 1);
        Screen("cleared", null, 2);
        Screen("downloaded", bytes, 3);
        const string key = "ci://cb99c05fb9724583823219f4c126d6f2.png";
        int count = (bytes.Length + 24575) / 24576;
        string Data(string side) => string.Join('\n', Enumerable.Range(0, count).Select(i =>
            $"[V2 {side} {i}/{count} {Math.Min(24576, bytes.Length - 24576 * i)}]"));
        const string name = "smoke-attachment.log";
        File.WriteAllText(Raw(name), $"""
            {Release}
            ATTACHMENT_STAGE {Run} WORLD
            ATTACHMENT_STAGE {Run} SERVER
            {Data("up DATA ec0a0363 -")}
            [V2 up STORED ec0a0363 cb99c05f {count}/{count} {bytes.Length}]
            ATTACHMENT_SUBMITTED {key}
            ATTACHMENT_STAGE {Run} FIRST
            [CHAT] <ChatImageTest> [[CICode,url={key},name=Attachment-{Tag}]]
            ATTACHMENT_FRAME uploaded {Texture}1 49 {Box}
            ATTACHMENT_STAGE {Run} CLEARED
            ATTACHMENT_CLEARED {key}
            ATTACHMENT_REHOVER {key}
            ATTACHMENT_STAGE {Run} RETURN
            [V2 down GET 4000df1d cb99c05f 0/0 35]
            {Data("down DATA 4000df1d cb99c05f")}
            [V2 down RECEIVED 4000df1d cb99c05f {count}/{count} {bytes.Length}]
            ATTACHMENT_FRAME downloaded {Texture}2 49 {Box}
            ATTACHMENT_VERIFIED {key} {bytes.Length}
            ATTACHMENT_END {Run} complete
            """);
        ClientCases.Collect(Dir, cases);
        ClientCases.Verify(Dir, Sha, cases);
        string original = File.ReadAllText(Proof(name));
        foreach (string corrupt in new[] { original.Replace("GET", "DATA"), original.Replace(" - 1/", " - 0/"),
                     original.Replace("REHOVER", "CLEARED"), original.Replace("4000df1d cb99c05f", "4000df1d 01234567"),
                     original.Replace("[[CICode", "file:///private/[[CICode"), original.Replace("STORED", "RECEIVED") })
        {
            File.WriteAllText(Proof(name), corrupt);
            Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, cases));
        }
        File.WriteAllText(Proof(name), original);
        File.WriteAllText(Proof("source.sha256"), Sha);
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, cases));
    }
}
