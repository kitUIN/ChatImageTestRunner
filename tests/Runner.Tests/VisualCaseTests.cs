using Runner.Testing;
using SkiaSharp;

namespace Runner.Tests;

// Synthetic frames are used only for verifying replay logic, never for game coverage.
public sealed class VisualCaseTests : IDisposable
{
    private const string Run = "20261231-001234-12345678";
    private static readonly string Sha = new('e', 64);
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("VisualCase-");
    public void Dispose() => root.Delete(true);

    [Theory]
    [InlineData("parse", "bare-off:disabled:a bare:texture:a cq-off:disabled:b cq:texture:b first:texture:c second:texture:d")]
    [InlineData("confirm", "gated:blocked:a prompt:dialog:a cancelled:blocked:a reprompt:dialog:a approved:texture:a unrelated:blocked:b")]
    [InlineData("layout", "edge-2:texture:a link-2:plain:link edge-1:texture:a link-1:plain:link")]
    [InlineData("settings", "original:texture:a controls:ui:a saved:ui:a restarted:texture:b")]
    [InlineData("reload", "before:texture:a after:texture:a")]
    [InlineData("recovery", "broken:FILE_LOAD_ERROR:broken missing:INVALID_IMAGE_URL:missing recovered:texture:c")]
    [InlineData("rejoin", "gated:blocked:a prompt:dialog:a approved:texture:a closed-1:blocked:a fresh-1:texture:b closed-2:blocked:a fresh-2:texture:c")]
    public async Task ChecksInteractionOrderActualRequestsAndFrameIdentity(string id, string sequence)
    {
        var dir = root.CreateSubdirectory(Run).FullName;
        string Raw(string path) => Path.Combine(dir, path);
        string Proof(string path) => Path.Combine(dir, "proof", path);
        void Log(string driver) => File.WriteAllText(Raw($"smoke-{driver}.log"),
            $"CHATIMAGE_RELEASE {Run} {Sha} 1.20.1 47.4.32 17\nCHATIMAGE_TEST {Run} complete\n");
        Log(id);
        if (id == "settings") Log("settings-restart");
        await using var fixture = await ClientCases.PrepareAsync(dir, [id], default);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        Dictionary<string, byte[]> downloaded = [];
        string? first = null;
        int tick = 0;
        foreach (var step in sequence.Split(' '))
        {
            string[] split = step.Split(':');
            string name = split[0], kind = split[1], key = split[2];
            int scale = id == "layout" && name.EndsWith("-1") ? 1 : 2;
            int gw = 854 / scale, gh = 480 / scale;
            int limit = name is "saved" or "after" or "restarted" ? 96 : 125;
            bool visible = kind == "texture";
            int width = visible ? limit : 0, height = width / 2;
            int left = visible ? 15 : 0, top = visible ? gh - height - 7 : 0;
            int session = id == "rejoin" && name.EndsWith("-1") ? 2 : id == "rejoin" && name.EndsWith("-2") ? 3 : 1;
            int world = name == "restarted" || session == 3 ? 2 : 1;
            int pid = name == "restarted" ? 101 : 100;
            int opens = name is "controls" or "saved" ? 1 : session - 1;
            if ((visible || name is "broken" or "missing") && !downloaded.ContainsKey(key))
            {
                using var reply = await http.GetAsync(fixture.Url + key + ".png" + (name == "bare" ? "?x=1&y=2" : ""));
                downloaded.Add(key, await reply.Content.ReadAsByteArrayAsync());
            }
            using var screen = new SKBitmap(854, 480);
            using var canvas = new SKCanvas(screen);
            canvas.Clear(SKColors.Black);
            screen.SetPixel(0, 0, SKColors.White);
            if (visible)
            {
                first ??= name;
                using var source = SKBitmap.Decode(downloaded[key]);
                canvas.DrawBitmap(source, SKRect.Create(left * scale, top * scale, width * scale, height * scale));
            }
            using var frame = screen.Encode(SKEncodedImageFormat.Png, 100);
            File.WriteAllBytes(Raw(name + ".png"), frame.ToArray());
            string row = string.Join(',', Run, name, kind, key, $"Visual-{Run}-{world}", session, pid, gw, gh, 8, gh - 32,
                left, top, width, height, limit, downloaded.Count, name == "bare-off" ? "false" : "true",
                name == "cq-off" ? "false" : "true", "false", name is "approved" or "unrelated" ? "true" : "false", opens, ++tick);
            File.AppendAllText(Raw("visual.csv"), row + "\n");
        }
        ClientCases.Collect(dir, [id]);
        void Replay() => ClientCases.Verify(dir, Sha, [id]);
        Replay();
        string original = File.ReadAllText(Proof("visual.csv"));
        File.WriteAllText(Proof("visual.csv"), original.Replace(Run, "wrong-run"));
        Assert.Throws<InvalidDataException>(Replay);
        if (id == "settings")
        {
            File.WriteAllText(Proof("visual.csv"), original.Replace(",101,", ",100,"));
            Assert.Throws<InvalidDataException>(Replay);
        }
        File.WriteAllText(Proof("visual.csv"), original);
        var requests = File.ReadAllText(Proof("requests.txt"));
        File.AppendAllText(Proof("requests.txt"), "GET /unexpected.png 200\n");
        Assert.Throws<InvalidDataException>(Replay);
        File.WriteAllText(Proof("requests.txt"), requests);
        File.Delete(Proof(first + ".png"));
        Assert.Throws<InvalidDataException>(Replay);
    }
}
