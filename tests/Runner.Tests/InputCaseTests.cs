using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Runner.Testing;
using SkiaSharp;

namespace Runner.Tests;

// Synthetic fixtures exercise the archive parser only. No game coverage is credited here.
public sealed class InputCaseTests : IDisposable
{
    private const string Run = "20261229-154743-2e1651ca";
    private const string Tag = "2e1651ca";
    private const string Prefix = "Input-" + Run + "-";
    private static readonly string Sha = new('a', 64);
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("RunnerInput-");
    private readonly List<Row> rows = [];
    private readonly Dictionary<int, string> images = [];
    private int frame;
    private sealed record Row(string kind, string value);
    private string Dir => Directory.CreateDirectory(Path.Combine(root.FullName, Run)).FullName;
    private string FileAt(string name) => Path.Combine(Dir, name);
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Token(int n) => $"ci-draft://{n:x26}.png";
    private static string Ref(int n) => $"ci://{n:x32}.png";
    private static string Code(string s) => $"[[CICode,url={s}]]";
    private static string Name(int n) => $"图 {n},样本.png";
    private static string Transfer(int n) => $"12341234-aaaa-bbbb-cccc-{n:x12}";
    private void Add(string kind, string value) => rows.Add(new(kind, value));
    public void Dispose() => root.Delete(true);

    private void Source(int n)
    {
        using var bitmap = new SKBitmap(32, 16);
        uint seed = Convert.ToUInt32(Tag, 16) ^ ((uint)n * 0x1f137b);
        for (int y = 0; y < 16; y++)
        for (int x = 0; x < 32; x++)
            bitmap.SetPixel(x, y, new SKColor(0xff000000 | (BitOperations.RotateLeft(seed, x) ^ (uint)y * 0x35a987)));
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var data = png.ToArray();
        File.WriteAllBytes(FileAt($"source-{n}.png"), data);
        images[n] = $"{data.Length} {Hash(data)}";
    }

    private void Frame()
    {
        string name = $"input-{++frame}.png";
        using var bitmap = new SKBitmap(854, 480);
        bitmap.Erase(new SKColor(21, (byte)frame, 73));
        bitmap.SetPixel(1, 1, SKColors.White);
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        var data = png.ToArray();
        File.WriteAllBytes(FileAt(name), data);
        Add("frame", $"{name} {Hash(data)}");
    }

    private void Upload(int n, bool held = false)
    {
        string body = $"{Transfer(n)} {images[n]}";
        Add("put", body);
        Add(held ? "hold" : "stored", body + " " + Ref(n));
    }

    private void Send(string text)
    {
        Add("send", text);
        Add("echo", text);
    }

    private void Prepare(string id)
    {
        Add("world", Prefix + "1");
        for (int i = 1; i <= 4; ++i) Source(i);
        switch (id)
        {
            case "paste-text":
                Add("text", "1|1|prefix-text-" + Tag);
                Add("unsupported", "1|1|prefix-text-" + Tag);
                Add("edited", "prefix-text-" + Tag + "!");
                Frame();
                Add("other-screen", "1|0|plain-" + Tag);
                break;
            case "drop":
                Add("cursor-before", "leftright|4");
                Add("drop", $"{Name(1)}|skip.txt|{Name(2)}");
                string raw = $"left {Token(1)} {Token(2)} ";
                Add("cursor", $"{Token(1)}|{Token(2)}|{raw}right|{raw.Length}");
                Frame();
                Add("selection-before", "leftSLOTright|SLOT");
                Add("drop", $"{Name(2)}|skip.txt|{Name(1)}");
                string selected = $"left{Code(Token(2))}{Code(Token(1))}";
                Add("selection", $"{Token(2)}|{Token(1)}|{selected}right|{selected.Length}");
                Frame();
                break;
            case "paste-image":
                for (int i = 1; i <= 2; i++)
                {
                    string bare = $"paste-{i} " + (i == 1 ? Code(Token(i)) : Token(i));
                    string value = bare + (i == 1 ? "!" : " !");
                    Add(i == 1 ? "files" : "bitmap", "1|1|" + bare);
                    Add("edited", value);
                    Frame();
                    Add("submit", value);
                    Upload(i);
                    string sent = value.Replace(Token(i), Ref(i));
                    Send(sent);
                    Add("history", sent);
                    Frame();
                }
                break;
            case "draft":
                Add("suggest", "/ci_control_" + Tag);
                Add("uri-tab", images[1].Split(' ')[1]);
                Add("drop", Name(1));
                Add("draft", Code(Token(1)));
                Add("token-tab", "/chatimage url " + Token(1));
                Add("drop", Name(1));
                Add("limit", Code(Token(2)).PadLeft(256, 'x'));
                Add("drop", Name(1));
                Add("over-limit", new string('x', 257 - Code(Token(1)).Length));
                Add("notice", "draft_too_long.chatimage.exception");
                Add("rejected-command", "/chatimage send \"" + new string(',', 50) + "\" https://example.invalid/preview.png");
                Frame();
                Add("drop", Name(1));
                Add("delete-before", "draft-" + Tag + Code(Token(3)));
                Add("deleted", "draft-" + Tag);
                Add("submit", "draft-" + Tag);
                Send("draft-" + Tag);
                Add("history", "draft-" + Tag);
                break;
            case "multi":
                Add("drop", $"{Name(1)}|{Name(2)}");
                string draft = "pair " + Code(Token(1)) + Code(Token(2)) + "!";
                Add("submit", draft);
                Upload(2, true);
                Upload(1);
                Add("pending-edit", draft + "!");
                Add("deliver", Transfer(2));
                string pair = "pair " + Code(Ref(1)) + Code(Ref(2)) + "!";
                Send(pair);
                Add("preserved", draft + "!");
                Add("history", pair);
                Frame();
                Add("drop", $"{Name(3)}|{Name(4)}");
                Add("removed", images[4].Split(' ')[1]);
                string failed = "failed " + Code(Token(3)) + Code(Token(4));
                Add("submit", failed);
                Upload(3);
                Add("notice", "attachment_unavailable.chatimage.exception");
                Add("failed-draft", failed);
                Add("history", pair);
                Frame();
                break;
            case "cancel":
                for (int i = 1; i <= 3; i++)
                {
                    string pending = $"stop-{i} " + Code(Token(i));
                    Add("drop", Name(i));
                    Add("submit", pending);
                    Upload(i, true);
                    if (i == 1)
                    {
                        Add("escape", pending + "!");
                        Add("notice", "upload_cancelled.chatimage.message");
                    }
                    else Add("close", i.ToString());
                    if (i == 3)
                    {
                        Add("left", Prefix + "1");
                        Add("world", Prefix + "2");
                    }
                    Add("deliver", Transfer(i));
                    if (i == 1) { Add("preserved", pending + "!"); Frame(); }
                    if (i == 2) Add("closed", "0");
                    if (i == 3) Add("new-world", "new-" + Tag);
                }
                Add("drop", Name(4));
                Add("submit", "ok " + Code(Token(4)));
                Upload(4);
                Send("ok " + Code(Ref(4)));
                Add("history", "ok " + Code(Ref(4)));
                Frame();
                break;
        }
        File.WriteAllText(FileAt($"smoke-{id}.log"), $"CHATIMAGE_RELEASE {Run} {Sha} 1.20.1 47.4.32 17\nCHATIMAGE_TEST {Run} complete\n");
        File.WriteAllBytes(FileAt("input.json"), Trace(id));
        ClientCases.Collect(Dir, [id]);
        ClientCases.Verify(Dir, Sha, [id]);
    }

    private byte[] Trace(string id) => JsonSerializer.SerializeToUtf8Bytes(new { run = Run, id, events = rows });

    [Theory]
    [InlineData("drop", "cursor")]
    [InlineData("paste-text", "other-screen")]
    [InlineData("paste-image", "bitmap")]
    [InlineData("draft", "token-tab")]
    [InlineData("multi", "preserved")]
    [InlineData("cancel", "deliver")]
    public void ReplayRejectsMissingObservationsOrPrematureUploads(string id, string missing)
    {
        Prepare(id);
        string file = FileAt("proof/input.json");
        var original = File.ReadAllBytes(file);
        rows.Insert(1, new("put", $"{Transfer(1)} {images[1]}"));
        File.WriteAllBytes(file, Trace(id));
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, [id]));
        rows.RemoveAt(1);
        rows.RemoveAt(rows.FindIndex(r => r.kind == missing));
        File.WriteAllBytes(file, Trace(id));
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, [id]));
        File.WriteAllBytes(file, original);
        File.WriteAllBytes(FileAt("proof/source-1.png"), File.ReadAllBytes(FileAt("source-2.png")));
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, [id]));
    }

    [Fact]
    public void ReversedAcknowledgementsDoNotReverseDraftOrder()
    {
        Prepare("multi");
        string swapped = "pair " + Code(Ref(2)) + Code(Ref(1)) + "!";
        for (int i = 0; i < rows.Count; i++)
            if (rows[i].kind is "send" or "echo" or "history") rows[i] = rows[i] with { value = swapped };
        File.WriteAllBytes(FileAt("proof/input.json"), Trace("multi"));
        Assert.Throws<InvalidDataException>(() => ClientCases.Verify(Dir, Sha, ["multi"]));
    }
}
