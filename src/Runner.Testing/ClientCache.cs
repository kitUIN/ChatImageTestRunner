using System.Text.Json;
using System.Text.RegularExpressions;
using SkiaSharp;
using static Runner.Testing.ClientProof;

namespace Runner.Testing;

public static partial class ClientCases
{
    private readonly record struct CacheBox(int X, int Y, int W, int H, int GuiWidth, int GuiHeight);

    private static void VerifyCache(string dir, string driver, string run, ClientLog log)
    {
        var expected = JsonSerializer.SerializeToElement(ClientFixtures.Config(run, driver));
        Require(JsonElement.DeepEquals(expected, Json(dir, "config.json")), "缓存测试配置或运行编号不符");
        var textures = new HashSet<string>();
        var pictures = new HashSet<string>();
        CacheBox Frame(string name, int disk = 0)
        {
            var f = log.Take().Split(' ');
            Require(f[0] == driver.ToUpperInvariant() + "_FRAME" && f[1] == name && Number(f[3]) > 0 &&
                    textures.Add(f[2]), $"未按顺序注册独立纹理 {name}");
            if (disk > 0)
                Require(f[4] == (disk == 1 ? "false" : "true") && Number(f[5]) >= disk,
                    $"纹理未逐出或磁盘缓存不足 {name}");
            var box = new CacheBox(Number(f[^6]), Number(f[^5]), Number(f[^4]), Number(f[^3]),
                Number(f[^2]), Number(f[^1]));
            CheckPreview(name, box, true);
            return box;
        }

        void CheckPreview(string name, CacheBox box, bool visible)
        {
            var image = MediaImage.Decode(Bytes(dir, name + ".png"));
            Require(pictures.Add(MediaFrames.Digest(image.Pixels)) &&
                    !BootFrame.IsTitleScreen(image.Pixels, image.Width, image.Height) &&
                    box.W == 120 && box.H == 60 && box.GuiWidth == (image.Width + 1) / 2 &&
                    box.GuiHeight == (image.Height + 1) / 2 &&
                    box.X <= box.GuiWidth - box.W && box.Y <= box.GuiHeight - box.H,
                $"重复的缓存截图或预览框错误 {name}");
            Require(Matches(image, box, name == "second") == visible, $"缓存预览像素不符 {name}");
        }

        string tag = run[^8..];
        if (driver == "history")
        {
            Require(Json(dir, "requests.json").EnumerateArray().Select(n => n.GetString()).SequenceEqual(["A", "B"]),
                "历史图像须各下载一次且只能按 A、B 顺序请求");
            log.Expect("HISTORY_CONFIG texture=0 memory=0 disk=8");
            log.Expect($"HISTORY_STAGE {run} WORLD");
            string prefix = log.MediaPrefix(tag);
            foreach (string name in new[] { "A", "B" })
            {
                var source = MediaImage.Decode(Bytes(dir, $"source-{name}.png"), true);
                Require(source.Width == 120 && source.Height == 60 &&
                        Matches(source, new CacheBox(0, 0, 120, 60, 120, 60), name == "B"),
                    "历史图像源文件不符合预期");
                log.Expect($"HISTORY_STAGE {run} {(name == "A" ? "FIRST" : "SECOND")}");
                log.Expect($"{ClientLog.Chat}[[CICode,url={prefix}{name}.png,name=History-{name}]]");
                if (name == "A") Frame("first", 1);
                else Frame("second", 2);
            }
            log.Expect($"HISTORY_STAGE {run} RETURN");
            Frame("restored", 2);
        }
        else
        {
            byte[] source = Bytes(dir, "preserved-source.png");
            Require(!File.Exists(Path.Combine(dir, $"input {tag}, upload.png")) && source.Length > 30000 &&
                    MediaFrames.Digest(source) == Text(dir, "source.sha256", 128).Trim(), "附件未移走、摘要错误或过小");
            var image = MediaImage.Decode(source, true);
            Require(image.Width == 240 && image.Height == 120 &&
                    Matches(image, new CacheBox(0, 0, 240, 120, 240, 120), false), "原始附件图像不符合预期");
            log.Expect($"ATTACHMENT_STAGE {run} WORLD");
            log.Expect($"ATTACHMENT_STAGE {run} SERVER");
            var upload = Transfer(log, source.Length, true);
            // The game can echo the submitted message on either side of the driver's next tick.
            string? echo = log.Current.StartsWith(ClientLog.Chat) ? log.Take() : null;
            string submitted = log.Take();
            string key = Regex.Match(submitted, ClientLog.Key).Value;
            Require(key.Length > 0 && submitted == "ATTACHMENT_SUBMITTED " + key && key.Substring(5, 8) == upload.Ref,
                "附件提交与服务器存储记录不符");
            log.Expect($"ATTACHMENT_STAGE {run} FIRST");
            Require((echo ?? log.Take()) == $"{ClientLog.Chat}[[CICode,url={key},name=Attachment-{tag}]]",
                "附件回显包含本地路径、引用错误或缺失");
            var box = Frame("uploaded");
            log.Expect($"ATTACHMENT_STAGE {run} CLEARED");
            log.Expect($"ATTACHMENT_CLEARED {key}");
            CheckPreview("cleared", box, false);
            log.Expect($"ATTACHMENT_REHOVER {key}");
            log.Expect($"ATTACHMENT_STAGE {run} RETURN");
            var download = Transfer(log, source.Length, false);
            Require(upload.Ref == download.Ref && upload.Id != download.Id, "附件的上传与下载传输标识或引用不符");
            Frame("downloaded");
            log.Expect($"ATTACHMENT_VERIFIED {key} {source.Length}");
        }
        log.End();
    }

    private static (string Id, string Ref) Transfer(ClientLog log, int size, bool upload)
    {
        string side = upload ? "up" : "down";
        string terminal = upload ? "STORED" : "RECEIVED";
        string? id = null, reference = null;
        var pieces = new HashSet<int>();
        int count = 0;
        for (int n = 0; ; n++)
        {
            var match = Regex.Match(log.Take(), @"\A" + ClientLog.V2 + @"\z");
            var fields = match.Groups;
            Require(match.Success && fields[1].Value == side && fields[3].Value == (id ??= fields[3].Value),
                "缺少附件传输事件或传输标识混用");
            string kind = fields[2].Value, key = fields[4].Value;
            int index = Number(fields[5].Value), total = Number(fields[6].Value), bytes = Number(fields[7].Value);
            if (!upload && n == 0)
            {
                Require(kind == "GET" && index == 0 && total == 0 && bytes > 0 && key != "-", "附件下载未以 GET 开始");
                reference = key;
                continue;
            }
            if (count == 0) count = total;
            Require(total == count && count is >= 2 and <= 4096 &&
                    (size - 1) / 24576 < count && count <= 1 + (size - 1) / 4096,
                "附件分片总数不符");
            if (kind == terminal)
            {
                Require(index == count && pieces.Count == count && bytes == size && key != "-" &&
                    (upload || key == reference), "附件分片缺失或合并结果不符");
                return (id!, key);
            }
            // DATA reports the compressed wire size. Only terminal records report the original byte count.
            Require(kind == "DATA" && index < count && pieces.Add(index) && bytes is > 0 and <= 24576 &&
                    key == (upload ? "-" : reference), "附件分片重复、引用不符或额外下载");
        }
    }

    private static bool Matches(MediaImage image, CacheBox box, bool reverse)
    {
        Span<byte> red = stackalloc byte[64], green = stackalloc byte[64], blue = stackalloc byte[64];
        for (int i = 0; i < 4; i++)
        {
            int x = (int)Math.Round((box.X + box.W * (.25 + i % 2 * .5)) * image.Width / box.GuiWidth);
            int y = (int)Math.Round((box.Y + box.H * (.25 + i / 2 * .5)) * image.Height / box.GuiHeight);
            for (int p = 0; p < 64; p++)
            {
                var color = image.At(x - 4 + p % 8, y - 4 + p / 8);
                red[p] = color.Red;
                green[p] = color.Green;
                blue[p] = color.Blue;
            }
            red.Sort();
            green.Sort();
            blue.Sort();
            var median = new SKColor(red[32], green[32], blue[32]);
            if (!MediaImage.Close(median, MediaFrames.Colors[reverse ? 3 - i : i], 44)) return false;
        }
        return true;
    }
}
