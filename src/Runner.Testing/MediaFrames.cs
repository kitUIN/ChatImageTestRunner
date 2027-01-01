using System.Globalization;
using System.Text.RegularExpressions;
using SkiaSharp;
using static Runner.Testing.ClientProof;
using static Runner.Testing.MediaImage;

namespace Runner.Testing;

public static partial class MediaFrames
{
    private readonly record struct Geometry(int Width, int Height, double Scale, int Left, int Top,
        int W, int H, int GuiWidth, int GuiHeight)
    {
        public override string ToString() => $"{Left} {Top} {W} {H} {GuiWidth} {GuiHeight}";
    }

    private sealed record Capture(string Name, long Time, long Hit, Geometry Box, (int X, int Y) Pointer);

    public static (long HitNs, long FirstNs, long LastNs) Verify(string framesDir, byte[] source,
        string seed, string role, string caseId, int message, string asset, bool checkPlayback = true) => Read(() =>
    {
        Require(source.AsSpan().SequenceEqual(Generate(seed, role, caseId, message, asset)), "联机原始素材不符");
        var rows = Captures(framesDir);
        int pos = 0;
        VerifyAsset(framesDir, asset, Marker(seed, role, caseId, message, asset), rows, ref pos, checkPlayback);
        Require(pos == rows.Count, "联机预览帧序列多余");
        return (rows[0].Hit, rows[0].Time, rows[^1].Time);
    });

    internal static string[] VerifyClient(string folder, string seed, string driver, string? only)
    {
        var manifest = Json(folder, "fixtures.json");
        Require(manifest.GetProperty("generator").GetString() == Generator &&
                manifest.GetProperty("seed").GetString() == seed &&
                manifest.GetProperty("role").GetString() == "A" &&
                manifest.GetProperty("case_id").GetString() == driver &&
                manifest.GetProperty("message").GetInt32() == 1, "媒体素材与本次会话不匹配");
        var rows = Captures(folder);
        var boxes = new List<string>();
        int pos = 0;
        foreach (string asset in Assets)
        {
            string marker = Marker(seed, "A", driver, 1, asset);
            string file = $"{seed}-{asset}";
            var spec = manifest.GetProperty("files").GetProperty(asset);
            var source = Bytes(folder, file);
            int count = Count(asset);
            Require(spec.GetProperty("file").GetString() == file &&
                    spec.GetProperty("sha256").GetString() == Digest(source) &&
                    spec.GetProperty("size").GetInt32() == source.Length &&
                    spec.GetProperty("marker").GetString() == marker &&
                    spec.GetProperty("frames").GetInt32() == count &&
                    spec.GetProperty("width").GetInt32() == (count == 1 ? 240 : 128) &&
                    spec.GetProperty("height").GetInt32() == (count == 1 ? 120 : 96) &&
                    spec.GetProperty("durations_ms").EnumerateArray().Select(x => x.GetInt32())
                        .SequenceEqual(Enumerable.Repeat(count == 1 ? 0 : DelayMs, count)), $"素材摘要或元数据错误 {asset}");
            VerifySource(source, marker, count);
            // Timing belongs to the GIF case and to the commands that actually send animated images.
            // All cases still validate the captured files, markers, geometry and their binding to the run.
            bool sharedTiming = (driver == "gif" && only == "media") || (driver == "chat-commands" && only == "chat");
            boxes.Add(VerifyAsset(folder, asset, marker, rows, ref pos, !sharedTiming));
        }
        Require(pos == rows.Count, "媒体预览帧序列多余");
        return boxes.ToArray();
    }

    // Check the actual bytes as well as the manifest. Older runs used a different PNG/GIF encoder.
    private static void VerifySource(byte[] source, string marker, int count)
    {
        if (count == 1)
        {
            var image = Decode(source, small: true);
            Require(image.Width == 240 && image.Height == 120 && image.Sample(.5, .5).Alpha == 0 &&
                    image.Sample(.5, .25).Alpha == 0 && ChartMatches(image, marker, null), "原始 PNG 不符");
            return;
        }

        using var codec = SKCodec.Create(new MemoryStream(source));
        Require(codec is { EncodedFormat: SKEncodedImageFormat.Gif, Info.Width: 128, Info.Height: 96 } &&
                codec.FrameCount == count && (count != 16 || source.Length > 49152), "原始 GIF 大小或帧数不符");
        using var bitmap = new SKBitmap(128, 96, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        for (int i = 0; i < count; i++)
        {
            Require(codec.GetFrameInfo(i, out var info) && info.Duration == DelayMs &&
                    codec.GetPixels(bitmap.Info, bitmap.GetPixels(), new SKCodecOptions(i)) == SKCodecResult.Success &&
                    GifIndex(new MediaImage(bitmap.Bytes, 128, 0, 0, 128, 96), marker, count) == i,
                    "原始 GIF 帧序号、水印或时长不符");
        }
    }

    internal static IEnumerable<string> PreviewNames(string dir) => Captures(dir).Select(r => r.Name + ".png");

    private static List<Capture> Captures(string dir)
    {
        var rows = new List<Capture>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var text = new StringReader(Text(dir, "frames.csv"));
        while (text.ReadLine() is { } line)
        {
            string[] f = line.Split(',');
            Require(rows.Count < 512 && f.Length == 14 && seen.Add(f[0]) &&
                    Regex.IsMatch(f[0], @"\A(?:(?:gif|chunks)-(?:[0-9]{3}|away|return)|chart|away|return)\z"),
                "非法或重复的媒体帧名");
            long time = long.Parse(f[1], NumberStyles.None, CultureInfo.InvariantCulture);
            long hit = long.Parse(f[2], NumberStyles.None, CultureInfo.InvariantCulture);
            double scale = double.Parse(f[5], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            var b = new Geometry(Number(f[3]), Number(f[4]), scale, Number(f[6]), Number(f[7]),
                Number(f[8]), Number(f[9]), Number(f[10]), Number(f[11]));
            int x = Number(f[12]), y = Number(f[13]);
            Require((rows.Count == 0 || time > rows[^1].Time) && hit <= time && scale is > 0 and <= 64 &&
                    b.Width is > 0 and <= 8192 && b.Height is > 0 and <= 8192 &&
                    Math.Ceiling(b.Width / scale) == b.GuiWidth && Math.Ceiling(b.Height / scale) == b.GuiHeight &&
                    b.W > 0 && b.H > 0 && b.Left <= b.GuiWidth - b.W && b.Top <= b.GuiHeight - b.H &&
                    x < b.GuiWidth && y < b.GuiHeight, $"预览框、指针或时间戳错误 {f[0]}");
            rows.Add(new Capture(f[0], time, hit, b, (x, y)));
        }
        Require(rows.Count > 0, "缺少媒体帧");
        return rows;
    }

    private static MediaImage Preview(string dir, Capture row, bool cropped)
    {
        var b = row.Box;
        static int Edge(int position, int size, int gui) => (int)Math.Floor((double)position * size / gui + .5);
        int x = Edge(b.Left, b.Width, b.GuiWidth), y = Edge(b.Top, b.Height, b.GuiHeight);
        int w = Edge(b.Left + b.W, b.Width, b.GuiWidth) - x;
        int h = Edge(b.Top + b.H, b.Height, b.GuiHeight) - y;
        var image = Decode(Bytes(dir, row.Name + ".png"), small: true);
        Require(w > 0 && h > 0 && image.Width == (cropped ? w : b.Width) && image.Height == (cropped ? h : b.Height),
            $"游戏帧尺寸错误 {row.Name}");
        return cropped ? image : image with { Left = x, Top = y, Width = w, Height = h };
    }

    private static string VerifyAsset(string dir, string asset, string marker, List<Capture> rows, ref int pos,
        bool checkPlayback)
    {
        int count = Count(asset);
        string prefix = count switch { 1 => "", 4 => "gif-", _ => "chunks-" };
        int first = pos;
        Require(pos < rows.Count && rows[pos].Name == (count == 1 ? "chart" : prefix + "000"), $"缺少首帧 {asset}");
        var start = rows[pos++];
        if (count > 1)
            while (pos < rows.Count && rows[pos].Name == prefix + (pos - first).ToString("D3", CultureInfo.InvariantCulture))
                pos++;
        int end = pos;
        Require(pos + 1 < rows.Count && rows[pos].Name == prefix + "away" && rows[pos + 1].Name == prefix + "return",
            $"移开、返回或连续采样证据缺失 {asset}");
        var away = rows[pos++];
        var back = rows[pos++];
        var box = start.Box;
        Require(Math.Abs(box.W - box.H * (count == 1 ? 2.0 : 128.0 / 96)) < 2 &&
                start.Pointer != (0, 0) && away.Pointer == (0, 0) && back.Pointer == start.Pointer &&
                away.Hit == start.Hit && back.Hit > away.Time &&
                (first == 0 || start.Hit > rows[first - 1].Time), $"预览宽高比或悬浮事件不符 {asset}");
        for (int i = first; i < pos; i++)
            Require(rows[i].Box == box && (i >= end || rows[i].Hit == start.Hit && rows[i].Pointer == start.Pointer),
                $"采样过程中预览框或指针发生变化 {asset}");

        var absent = Preview(dir, away, false);
        var restored = Preview(dir, back, false);
        Require(StampOf(absent) is null, $"移开后仍显示预览 {asset}");
        if (count == 1)
            Require(!Quadrants(absent) && ChartMatches(Preview(dir, start, false), marker, absent) &&
                    ChartMatches(restored, marker, absent), "静态预览水印、色块、圆环或透明区域错误");
        else
        {
            Require(GifIndex(restored, marker, count) >= 0, $"GIF 重新悬浮后未恢复 {asset}");
            Playback(dir, rows, first, end, marker, count, checkPlayback);
        }
        return box.ToString();
    }

    private static (string Marker, int Index)? StampOf(MediaImage image)
    {
        ulong bits = 0;
        foreach (int row in (ReadOnlySpan<int>)[0, 1, 11])
        for (int col = 0; col < 16; col++)
        {
            var p = image.Sample((col + .5) / 16, (row + .5) / 12);
            bool white = p.Red >= 200 && p.Green >= 200 && p.Blue >= 200;
            if (!white && (p.Red > 55 || p.Green > 55 || p.Blue > 55)) return null;
            bits = (bits << 1) | (white ? 1u : 0u);
        }
        int index = (int)(bits >> 4) & 15;
        if (((bits >> 8) & 255) != 0xa5 || index + (int)(bits & 15) != 15) return null;
        return ((bits >> 16).ToString("x8", CultureInfo.InvariantCulture), index);
    }

    private static bool Quadrants(MediaImage image) => Enumerable.Range(0, 4).All(i =>
        Close(image.Sample(.25 + i % 2 * .5, .25 + i / 2 * .5), Colors[i]));

    internal static bool ChartMatches(MediaImage image, string marker, MediaImage? away)
    {
        if (StampOf(image) != (marker, 0) || !Quadrants(image) || !Close(image.Sample(.42, .5), SKColors.White) ||
            !Close(image.Sample(.58, .5), SKColors.White)) return false;
        var center = image.Sample(.5, .5);
        var gutter = image.Sample(.5, .25);
        if (away is { } background)
        {
            // The tooltip can cover a heart at the center and a chat glyph in the gutter.
            static SKColor Through(SKColor p) => new((byte)((256 + p.Red + 8) / 17), (byte)((p.Green + 8) / 17),
                (byte)((256 + p.Blue + 8) / 17));
            var a = Through(background.Sample(.5, .5));
            var b = Through(background.Sample(.5, .25));
            if (!Close(a, b, 12)) return Close(a, center, 3) && Close(b, gutter, 3);
        }
        return Close(center, SKColors.Black, 64) && Close(center, gutter, 12);
    }

    private static int GifIndex(MediaImage image, string marker, int count) =>
        StampOf(image) is { } s && s.Marker == marker && s.Index < count &&
        Close(image.Sample(.5, .5), Colors[s.Index % 4]) ? s.Index : -1;

    private static void Playback(string folder, List<Capture> rows, int first, int end, string marker, int count,
        bool checkPlayback)
    {
        const long delay = DelayMs * 1_000_000L;
        long since = rows[first].Time;
        int previous = -1, streak = 0, longest = 0;
        for (int i = first; i < end; i++)
        {
            var row = rows[i];
            int frame = GifIndex(Preview(folder, row, i != first), marker, count);
            Require(frame >= 0, $"GIF 水印、帧序号或颜色错误 {row.Name}");
            if (!checkPlayback) continue;
            if (i > first && row.Time - rows[i - 1].Time > delay)
                throw new InvalidDataException(FormattableString.Invariant(
                    $"GIF 采样中断 {rows[i - 1].Name} → {row.Name}，间隔 {(row.Time - rows[i - 1].Time) / 1e6:0.######} ms，阈值 {DelayMs} ms"));
            if (frame == previous)
            {
                if (row.Time - since > 4 * delay)
                    throw new InvalidDataException(FormattableString.Invariant(
                        $"GIF 停滞 {row.Name}，第 {frame} 帧持续 {(row.Time - since) / 1e6:0.######} ms，阈值 {4 * DelayMs} ms"));
            }
            else
            {
                since = row.Time;
                streak = previous >= 0 && frame == (previous + 1) % count ? streak + 1 : 0;
                longest = Math.Max(longest, streak);
                previous = frame;
            }
        }
        if (!checkPlayback) return;
        Require(longest >= 2 * count && rows[end - 1].Time - rows[first].Time >= (2 * count + 4) * delay,
            $"未采集到 {count} 帧 GIF 的两个连续周期及尾段");
    }
}
