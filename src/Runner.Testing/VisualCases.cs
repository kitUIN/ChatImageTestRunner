using System.Globalization;
using static Runner.Testing.ClientProof;

namespace Runner.Testing;

public static partial class ClientCases
{
    // The driver supplies measurements. Replay derives expected requests, geometry and pixel markers independently.
    private sealed record Visual(string Name, string State, string Key, int Requests, int Session = 1, int Limit = 125);

    private static Visual[] Expectations(string driver) => driver switch
    {
        "parse" => [new("bare-off", "disabled", "a", 0), new("bare", "texture", "a", 1),
            new("cq-off", "disabled", "b", 1), new("cq", "texture", "b", 2),
            new("first", "texture", "c", 3), new("second", "texture", "d", 4)],
        "confirm" => [new("gated", "blocked", "a", 0), new("prompt", "dialog", "a", 0),
            new("cancelled", "blocked", "a", 0), new("reprompt", "dialog", "a", 0),
            new("approved", "texture", "a", 1), new("unrelated", "blocked", "b", 1)],
        "layout" => [new("edge-2", "texture", "a", 1), new("link-2", "plain", "link", 1),
            new("edge-1", "texture", "a", 1), new("link-1", "plain", "link", 1)],
        "settings" => [new("original", "texture", "a", 1), new("controls", "ui", "a", 1),
            new("saved", "ui", "a", 1, Limit: 96), new("restarted", "texture", "b", 2, Limit: 96)],
        "reload" => [new("before", "texture", "a", 1), new("after", "texture", "a", 1, Limit: 96)],
        "recovery" => [new("broken", "decode-error", "broken", 1),
            new("missing", "INVALID_IMAGE_URL", "missing", 2), new("recovered", "texture", "c", 3)],
        "rejoin" => [new("gated", "blocked", "a", 0), new("prompt", "dialog", "a", 0),
            new("approved", "texture", "a", 1), new("closed-1", "blocked", "a", 1, 2),
            new("fresh-1", "texture", "b", 2, 2), new("closed-2", "blocked", "a", 2, 3),
            new("fresh-2", "texture", "c", 3, 3)],
        _ => throw new InvalidDataException("未登记的画面用例")
    };

    private static IEnumerable<string> VisualSteps(string driver) => Expectations(driver).Select(step => step.Name);

    private static void VerifyVisual(string dir, string driver, string run)
    {
        var steps = Expectations(driver);
        string[] Lines(string name) => Text(dir, name).ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        var rows = Lines("visual.csv");
        var requests = Lines("requests.txt");
        Require(steps.Length == rows.Length && requests.Length == steps[^1].Requests + 1 && requests[0] == run,
            "操作、HTTP 请求数量或运行编号不符");
        int pid = 0, count = 0;
        long previous = 0;
        var tag = run[^8..];
        var images = new HashSet<string>();
        for (int i = 0; i < steps.Length; i++)
        {
            var expected = steps[i];
            var name = expected.Name;
            var f = rows[i].Split(',');
            bool restart = name == "restarted";
            int world = restart || expected.Session == 3 ? 2 : 1;
            Require(f.Length == 23 && f[0] == run && f[1] == name && f[3] == expected.Key &&
                f[4] == $"Visual-{run}-{world}" && Number(f[5]) == expected.Session,
                $"世界、引用或操作顺序不符 {name}");
            Require(expected.State == "decode-error" ? f[2] is "IMAGE_TYPE_NOT_SUPPORT" or "FILE_LOAD_ERROR" or "OTHER_ERROR"
                : f[2] == expected.State, $"预览状态不符 {name}");
            int process = Number(f[6]);
            long time = long.Parse(f[22], CultureInfo.InvariantCulture);
            Require(process > 0 && (i == 0 || (process != pid) == restart) && (restart || time > previous),
                $"进程或采样时间不符 {name}");
            pid = process;
            previous = time;
            int gw = Number(f[7]), gh = Number(f[8]), x = Number(f[9]), y = Number(f[10]);
            int left = Number(f[11]), top = Number(f[12]), w = Number(f[13]), h = Number(f[14]);
            Require(Number(f[15]) == expected.Limit && Number(f[16]) == expected.Requests &&
                f[17] == (name == "bare-off" ? "false" : "true") && f[18] == (name == "cq-off" ? "false" : "true")
                && f[19] == "false" && f[20] == (name is "approved" or "unrelated" ? "true" : "false")
                && Number(f[21]) == (name is "controls" or "saved" ? 1 : expected.Session - 1),
                $"配置、授权或请求时序不符 {name}");
            if (expected.Requests > count)
            {
                string query = name == "bare" ? "?x=1&y=2" : "";
                int status = name == "missing" ? 404 : 200;
                Require(requests[++count] == $"GET /{tag}-{expected.Key}.png{query} {status}",
                    $"请求地址或 HTTP 状态不符 {name}");
            }

            var image = MediaImage.Decode(Bytes(dir, name + ".png"));
            int scale = driver == "layout" && name.EndsWith("-1") ? 1 : 2;
            Require(gw == (image.Width + scale - 1) / scale && gh == (image.Height + scale - 1) / scale &&
                !BootFrame.IsTitleScreen(image.Pixels, image.Width, image.Height), $"GUI 缩放或画面不符 {name}");
            if (expected.State != "disabled")
                Require(x > 0 && x < gw && y > 0 && y < gh, $"聊天命中坐标无效 {name}");
            if (expected.State != "texture")
            {
                Require((left, top, w, h) == (0, 0, 0, 0), $"错误或未授权时出现图片 {name}");
                // A hidden preloaded image or stale preview must not survive behind an ordinary tooltip.
                if (expected.State is "plain" or "blocked" or "disabled")
                {
                    var box = new CacheBox(Math.Max(6, Math.Min(x + 6, gw - 133)) + 1,
                        Math.Max(6, Math.Min(y - 6, gh - 70)) + 1, 125, 62, gw, gh);
                    Require(!Matches(image, box, false), $"未移除旧预览 {name}");
                }
                continue;
            }
            int width = expected.Limit;
            Require(w == width && h == width / 2 && left == Math.Max(6, Math.Min(x + 6, gw - w - 8)) + 1 &&
                top == Math.Max(6, Math.Min(y - 6, gh - h - 8)) + 1 && left + w < gw && top + h < gh,
                $"预览越界、位置或尺寸不符 {name}");
            var crop = image with { Left = left * scale, Top = top * scale, Width = w * scale, Height = h * scale };
            string marker = MediaFrames.Marker(tag, "A", driver, expected.Key[0] - 'a' + 1, "chart.png");
            Require(images.Add(MediaFrames.Digest(image.Pixels)) && MediaFrames.ChartMatches(crop, marker, null),
                $"预览帧重复或素材水印、比例、颜色不符 {name}");
        }
    }
}
