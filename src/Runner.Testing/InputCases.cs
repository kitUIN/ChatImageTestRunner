using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Runner.Testing.ClientProof;

namespace Runner.Testing;

/// <summary>Replay discrete input events against actual Game/Netty observations and per-run PNG bytes.</summary>
internal static class InputCases
{
    private const string Token = @"ci-draft://[0-9a-f]{26}\.png";
    private const string Reference = @"ci://[0-9a-f]{32}\.png";
    private static string Code(string token) => $"[[CICode,url={token}]]";
    private static string Name(int n) => $"图 {n},样本.png";
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static int Sources(string id) => id switch
    {
        "paste-text" or "draft" => 1,
        "drop" or "paste-image" => 2,
        "multi" or "cancel" => 4,
        _ => throw new InvalidDataException("未知输入驱动")
    };

    private static int Frames(string id) => id switch
    {
        "paste-image" => 4,
        "paste-text" or "draft" => 1,
        _ => 2
    };

    internal static string[] Files(string id) => ["input.json",
        .. Enumerable.Range(1, Sources(id)).Select(i => $"source-{i}.png"),
        .. Enumerable.Range(1, Frames(id)).Select(i => $"input-{i}.png")];

    internal static void Verify(string dir, string id, string run)
    {
        var root = Json(dir, "input.json");
        Require(root.GetProperty("run").GetString() == run && root.GetProperty("id").GetString() == id,
            "混入其他输入场景或运行");
        var events = root.GetProperty("events");
        Require(events.GetArrayLength() is > 0 and <= 128, "输入事件数量不符");
        var replay = new Replay(dir, run, events.EnumerateArray().ToArray());
        for (int n = 1; n <= Sources(id); ++n) replay.Source(n);
        replay.Expect("world", $"Input-{run}-1");
        switch (id)
        {
            case "drop": replay.Drop(); break;
            case "paste-text": replay.TextPaste(); break;
            case "paste-image": replay.ImagePaste(); break;
            case "draft": replay.Draft(); break;
            case "multi": replay.Multi(); break;
            case "cancel": replay.Cancel(); break;
        }
        replay.End(Frames(id));
    }

    private sealed class Replay(string dir, string run, JsonElement[] events)
    {
        private readonly string tag = run[^8..];
        private readonly Dictionary<int, string> sources = [];
        private readonly Dictionary<int, string> transfers = [];
        private readonly Dictionary<int, string> refs = [];
        private readonly HashSet<string> frames = [];
        private int index;

        internal void Source(int n)
        {
            var data = Bytes(dir, $"source-{n}.png", 8192);
            var (pixels, width, height) = BootFrame.Decode(data, small: true);
            Require(width == 32 && height == 16, "输入素材尺寸不符");
            uint seed = Convert.ToUInt32(tag, 16) ^ ((uint)n * 0x1f137b);
            for (int y = 0; y < height; ++y)
            for (int x = 0; x < width; ++x)
            {
                uint rgb = BitOperations.RotateLeft(seed, x) ^ (uint)y * 0x35a987;
                int offset = (y * width + x) * 4;
                Require(pixels[offset] == (byte)(rgb >> 16) && pixels[offset + 1] == (byte)(rgb >> 8)
                    && pixels[offset + 2] == (byte)rgb && pixels[offset + 3] == 255, "输入素材像素与本轮不符");
            }
            sources.Add(n, $"{data.Length} {Hash(data)}");
        }

        private string Kind => index < events.Length ? events[index].GetProperty("kind").GetString() ?? "" : "";
        private string Take(string expected)
        {
            Require(Kind == expected, $"输入事件 {index + 1} 应为 {expected}");
            var row = events[index++];
            string? value = row.GetProperty("value").GetString();
            Require(value is { Length: > 0 and <= 512 } && row.EnumerateObject().Count() == 2,
                "输入记录格式错误");
            return value;
        }

        internal void Expect(string expected, string value) =>
            Require(Take(expected) == value, $"输入事件 {index} 的 {expected} 数据不符");

        private static string[] Tokens(string draft, int count = 1)
        {
            var tokens = Regex.Matches(draft, Token).Select(m => m.Value).ToArray();
            Require(tokens.Distinct().Count() == count && tokens.Length == count, "附件草稿数量或标识错误");
            return tokens;
        }

        private void Frame()
        {
            string name = $"input-{frames.Count + 1}.png";
            var bytes = Bytes(dir, name);
            Expect("frame", $"{name} {Hash(bytes)}");
            var (pixels, width, height) = BootFrame.Decode(bytes);
            Require(!BootFrame.IsTitleScreen(pixels, width, height) && frames.Add(Hash(pixels)), "输入场景缺少独立游戏帧");
        }

        // Upload scheduling is asynchronous. Match by encoded source bytes and transfer ID,
        // then check the order of references in chat independently of completion order.
        private int Upload(int[] allowed, int hold = 0)
        {
            string kind = Kind;
            Require(kind is "put" or "stored" or "hold", "缺少上传或确认记录");
            var fields = Take(kind).Split(' ');
            Require(fields.Length == (kind == "put" ? 3 : 4) && Guid.TryParseExact(fields[0], "D", out var transfer)
                && transfer != Guid.Empty, "上传编号或字段错误");
            int slot = allowed.SingleOrDefault(i => sources[i] == $"{fields[1]} {fields[2]}");
            Require(slot != 0, "上传内容与选中素材不符");
            if (kind == "put")
            {
                Require(!transfers.ContainsValue(fields[0]) && transfers.TryAdd(slot, fields[0]), "重复上传");
            }
            else
            {
                Require((kind == "hold") == (slot == hold) && transfers.GetValueOrDefault(slot) == fields[0]
                    && Regex.IsMatch(fields[3], @"\A" + Reference + @"\z") && !refs.ContainsValue(fields[3])
                    && refs.TryAdd(slot, fields[3]), "确认与原上传不匹配或引用重复");
            }
            return slot;
        }

        private string Send(int n)
        {
            Upload([n]);
            Upload([n]);
            return refs[n];
        }

        private void Chat(string value)
        {
            Expect("send", value);
            Expect("echo", value);
        }

        internal void Drop()
        {
            Expect("cursor-before", "leftright|4");
            Expect("drop", $"{Name(1)}|skip.txt|{Name(2)}");
            Insertion("cursor", false);
            Frame();
            Expect("selection-before", "leftSLOTright|SLOT");
            Expect("drop", $"{Name(2)}|skip.txt|{Name(1)}");
            Insertion("selection", true);
            Frame();

            void Insertion(string action, bool code)
            {
                var fields = Take(action).Split('|');
                Require(fields.Length == 4 && Tokens(fields[2], 2).SequenceEqual(fields[..2]), "拖放顺序与已选图片不符");
                string content = code ? Code(fields[0]) + Code(fields[1]) : $" {fields[0]} {fields[1]} ";
                Require(fields[2] == $"left{content}right" && Number(fields[3]) == 4 + content.Length,
                    "拖放破坏了相邻文字、格式或光标位置");
            }
        }

        internal void TextPaste()
        {
            string text = $"prefix-text-{tag}";
            Expect("text", "1|1|" + text);
            Expect("unsupported", "1|1|" + text);
            Expect("edited", text + "!");
            Frame();
            Expect("other-screen", $"1|0|plain-{tag}");
        }

        internal void ImagePaste()
        {
            for (int n = 1; n <= 2; n++)
            {
                var row = Take(n == 1 ? "files" : "bitmap");
                string token = Tokens(row)[0];
                string raw = $"paste-{n} " + (n == 1 ? Code(token) : token);
                Require(row == "1|1|" + raw, "文件或位图粘贴格式错误");
                string draft = raw + (n == 1 ? "!" : " !");
                Expect("edited", draft);
                Frame();
                Expect("submit", draft);
                string sent = draft.Replace(token, Send(n), StringComparison.Ordinal);
                Chat(sent);
                Expect("history", sent);
                Frame();
            }
        }

        internal void Draft()
        {
            Expect("suggest", "/ci_control_" + tag);
            Expect("uri-tab", sources[1].Split(' ')[1]);
            Expect("drop", Name(1));
            string draft = Take("draft");
            string token = Tokens(draft)[0];
            Require(draft == Code(token), "草稿格式错误");
            Expect("token-tab", "/chatimage url " + token);
            Expect("drop", Name(1));
            string limit = Take("limit");
            Require(limit == new string('x', 256 - draft.Length) + Code(Tokens(limit)[0]), "恰好 256 字的草稿丢失");
            Expect("drop", Name(1));
            Expect("over-limit", new string('x', 257 - draft.Length));
            Expect("notice", "draft_too_long.chatimage.exception");
            Expect("rejected-command", "/chatimage send \"" + new string(',', 50) + "\" https://example.invalid/preview.png");
            Frame();
            Expect("drop", Name(1));
            string deleted = Take("delete-before");
            string text = "draft-" + tag;
            Require(deleted == text + Code(Tokens(deleted)[0]), "删除附件前的草稿不符");
            Expect("deleted", text);
            Expect("submit", text);
            Chat(text);
            Expect("history", text);
        }

        internal void Multi()
        {
            Expect("drop", $"{Name(1)}|{Name(2)}");
            string pair = Take("submit");
            var tokens = Tokens(pair, 2);
            Require(pair == "pair " + Code(tokens[0]) + Code(tokens[1]) + "!", "双图输入错误");
            for (int i = 0; i < 4; ++i) Upload([1, 2], 2);
            Expect("pending-edit", pair + "!");
            Expect("deliver", transfers[2]);
            string sent = "pair " + Code(refs[1]) + Code(refs[2]) + "!";
            Chat(sent);
            Expect("preserved", pair + "!");
            Expect("history", sent);
            Frame();
            Expect("drop", $"{Name(3)}|{Name(4)}");
            Expect("removed", sources[4].Split(' ')[1]);
            string failed = Take("submit");
            tokens = Tokens(failed, 2);
            Require(failed == "failed " + Code(tokens[0]) + Code(tokens[1]), "故障对照草稿不符");
            Send(3);
            Expect("notice", "attachment_unavailable.chatimage.exception");
            Expect("failed-draft", failed);
            Expect("history", sent);
            Frame();
        }

        internal void Cancel()
        {
            for (int i = 1; i <= 3; ++i)
            {
                Expect("drop", Name(i));
                string pending = Take("submit");
                Require(pending == $"stop-{i} " + Code(Tokens(pending)[0]), "取消前的输入错误");
                Upload([i], i);
                Upload([i], i);
                if (i == 1)
                {
                    Expect("escape", pending + "!");
                    Expect("notice", "upload_cancelled.chatimage.message");
                }
                else Expect("close", i.ToString());
                if (i == 3)
                {
                    Expect("left", $"Input-{run}-1");
                    Expect("world", $"Input-{run}-2");
                }
                Expect("deliver", transfers[i]);
                switch (i)
                {
                    case 1: Expect("preserved", pending + "!"); Frame(); break;
                    case 2: Expect("closed", "0"); break;
                    case 3: Expect("new-world", "new-" + tag); break;
                }
            }
            Expect("drop", Name(4));
            string final = Take("submit");
            Require(final == "ok " + Code(Tokens(final)[0]), "恢复发送输入错误");
            string sent = "ok " + Code(Send(4));
            Chat(sent);
            Expect("history", sent);
            Frame();
        }

        internal void End(int count) =>
            Require(index == events.Length && frames.Count == count, "额外输入、重复发言、路径泄露或证据缺失");
    }
}
