using System.Text;
using System.Text.RegularExpressions;
using static Runner.Testing.ClientProof;

namespace Runner.Testing;

internal sealed class ClientLog
{
    internal const string Run = @"[0-9]{8}-[0-9]{6}-[0-9a-f]{8}";
    internal const string Key = @"ci://[0-9a-f]{32}\.png";
    internal const string Chat = "[CHAT] <ChatImageTest> ";
    internal const string Help = "[CHAT] /chatimage help /chatimage send <name> <url> /chatimage url <url> /chatimage reload";
    internal const string FilteredProbe = "CHATIMAGE_FILTERED_REF";
    private const string FilteredSample =
        "[CHAT] [[CICode,url=ci://0123456789abcdef0123456789abcdef gif,name=loop,nsfw=true]]";
    private const string Url = @"http://127\.0\.0\.1:[0-9]{1,5}/[a-f0-9]{8}-";
    private const string Texture = @"minecraft:dynamic/chatimage/chatimage_[0-9]+ [0-9]+";
    private const string Box = @"(?: [0-9]+){6}";
    internal const string V2 = @"\[V2 (up|down) (GET|DATA|STORED|RECEIVED) ([a-f0-9]{8}) ([a-f0-9]{8}|-) ([0-9]+)/([0-9]+) ([0-9]+)\]";

    // Only the driver's fixed vocabulary and synthetic messages may leave the worker.
    private static readonly Regex Record = new(@"\A(?:" + string.Join('|', new[]
    {
        @"CHATIMAGE_RELEASE " + Run + @" [a-f0-9]{64} 1\.20\.1 47\.4\.32 17",
        "CHATIMAGE_BOOT " + Run + " rendered",
        "CHATIMAGE_WORLD " + Run + " editable",
        "CHATIMAGE_CHAT " + Run + " editable sent=1 uploads=0",
        "CHATIMAGE_COMMAND " + Run + " (?:send Demo|url)",
        "CHATIMAGE_RESET " + Run + " commands complete, input clean",
        "CHATIMAGE_TEST " + Run + " (?:stage [0-9]{1,2}|nested nsfw reflow history tooltip passed|selection draft settings passed|tellraw book show_text confirmation passed|complete|failed)",
        "CHATIMAGE_BOX [468]" + Box,
        "HISTORY_CONFIG texture=0 memory=0 disk=8",
        "(?:HISTORY|ATTACHMENT)_STAGE " + Run + " (?:WORLD|SERVER|FIRST|SECOND|RETURN|CLEARED)",
        "(?:HISTORY|ATTACHMENT)_END " + Run + " complete",
        "HISTORY_FRAME (?:first|second|restored) " + Texture + " (?:true|false) [0-9]+" + Box,
        "ATTACHMENT_FRAME (?:uploaded|downloaded) " + Texture + Box,
        "ATTACHMENT_(?:SUBMITTED|CLEARED|REHOVER) " + Key,
        "ATTACHMENT_VERIFIED " + Key + " [0-9]+",
        V2,
        Regex.Escape(Chat) + "chatimage-check-" + Run,
        Regex.Escape(Chat) + @"\[\[CICode,(?:name=Demo,)?url=" + Url +
            @"(?:chart\.png|loop\.gif|chunks\.gif|[AB]\.png)(?:,name=(?:chart\.png|loop\.gif|chunks\.gif|History-[AB]))?\]\]",
        Regex.Escape(Chat) + @"\[\[CICode,url=" + Key + @",name=Attachment-[0-9a-f]{8}\]\]",
        Regex.Escape(Help),
        FilteredProbe
    }) + @")\z", RegexOptions.CultureInvariant);

    internal static string Extract(string raw)
    {
        var output = new StringBuilder();
        using var input = new StringReader(raw);
        int number = 0;
        while (input.ReadLine() is { } line)
        {
            number++;
            int chat = line.IndexOf("[CHAT]", StringComparison.Ordinal);
            bool machine = line.StartsWith("CHATIMAGE_") || line.StartsWith("HISTORY_") ||
                           line.StartsWith("ATTACHMENT_") || line.StartsWith("[V2 ");
            if (line.Contains("CHATIMAGE_RELEASE ", StringComparison.Ordinal) && !line.StartsWith("CHATIMAGE_RELEASE "))
                line = "INVALID";
            else if (!machine && chat >= 0)
            {
                line = line[chat..];
                if (line == FilteredSample)
                    line = FilteredProbe;
                else if (line.StartsWith("[CHAT] /chatimage help ") && line.Contains("/chatimage send <name> <url>") &&
                    line.Contains("/chatimage url <url>") && line.Contains("/chatimage reload"))
                    line = Help;
                else if (!line.Contains("chatimage-check-") && !line.Contains("http://127.0.0.1:") &&
                         !line.Contains("Attachment-") && !line.Contains("History-") &&
                         !line.Contains("ci://") && !line.StartsWith("[CHAT] /chatimage "))
                    continue;
            }
            else if (!machine) continue;

            string kind = machine ? "driver" : "chat";
            bool valid = line.Length <= 512 && Record.IsMatch(line) && !(machine && line == FilteredProbe);
            output.Append(valid ? line : $"INVALID {kind} {number}").Append('\n');
            Require(output.Length <= 65536, "驱动事件过多");
        }
        return output.Length == 0 ? "INVALID\n" : output.ToString();
    }

    private readonly string[] lines;
    private int pos;

    internal ClientLog(string dir, string driver, string run, string sha)
    {
        string text = Text(dir, $"smoke-{driver}.log");
        lines = text.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n');
        string release = $"CHATIMAGE_RELEASE {run} {sha} 1.20.1 47.4.32 17";
        string complete = driver is "history" or "attachment" ? $"{driver.ToUpperInvariant()}_END {run} complete"
            : $"CHATIMAGE_TEST {run} complete";
        var unique = new HashSet<string>(StringComparer.Ordinal);
        string stage = "启动";
        foreach (string line in lines)
        {
            // Never echo the raw log (or an untrusted worker's free-form diagnostic).
            var invalid = Regex.Match(line, @"\AINVALID (chat|driver) ([1-9][0-9]{0,7})\z");
            if (invalid.Success)
                throw new InvalidDataException($"无法识别 {invalid.Groups[1].Value} 事件，阶段 {stage}，本机日志第 {invalid.Groups[2].Value} 行");
            Require(line.Length <= 512 && Record.IsMatch(line) && !line.EndsWith(" failed"), "驱动事件非法或执行失败");
            if ((line.StartsWith("CHATIMAGE_TEST ") && line.Contains(" stage ")) ||
                line.StartsWith("HISTORY_STAGE ") || line.StartsWith("ATTACHMENT_STAGE "))
                stage = line.Split(' ')[^1];
            var id = Regex.Match(line, Run);
            Require(!id.Success || id.Value == run, "混入其他运行的驱动事件");
            // Repeated media passes revisit stages 5–8 and may use the same preview rectangle.
            if (!line.StartsWith("CHATIMAGE_BOX ") && !Regex.IsMatch(line, @" stage [5-8]\z"))
                Require(unique.Add(line), "驱动步骤或回显重复");
        }
        Require(lines.Length >= 2 && lines[0] == release && lines[^1] == complete &&
                lines.Count(x => x.StartsWith("CHATIMAGE_RELEASE ")) == 1 && lines.Count(x => x == complete) == 1,
            "发布摘要、运行编号、版本或结束事件不符");
        pos = 1;
    }

    internal string Current => pos < lines.Length ? lines[pos] : "";
    internal string Take()
    {
        Require(pos < lines.Length - 1, "缺少驱动步骤");
        return lines[pos++];
    }

    internal void Expect(string expected) =>
        Require(Take() == expected, $"缺少或乱序的驱动步骤 {expected.Split(' ')[0]}");

    internal void End() => Require(pos == lines.Length - 1, "驱动步骤多余或乱序");

    internal string MediaPrefix(string tag)
    {
        var match = Regex.Match(string.Join('\n', lines), Url);
        Require(match.Success && match.Value.EndsWith(tag + "-", StringComparison.Ordinal) &&
                new Uri(match.Value).Port is > 0 and <= 65535, "未找到本次会话的回环媒体地址");
        return match.Value;
    }
}
