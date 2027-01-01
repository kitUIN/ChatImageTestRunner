using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Runner.Testing.ClientProof;

namespace Runner.Testing;

public static partial class ClientCases
{
    private static readonly string[] ChatFrames = ["selection", "long-command", "settings", "settings-edited", "reloaded"];
    private static readonly string[] BookFrames = ["tellraw", "book-hover", "book-confirm", "book-text"];

    public static string DriverCase(string[] cases)
    {
        Require(cases is { Length: > 0 and <= 4 } && cases.Distinct().Count() == cases.Length,
            "单人用例为空或重复");
        if (cases.Length == 1 && (IsVisual(cases[0]) || IsInput(cases[0]))) return cases[0];
        if (cases is ["history"] or ["attachment"]) return cases[0];
        if (cases.All(c => c is "media" or "gif")) return cases.Contains("gif") ? "gif" : "media";
        Require(cases.All(c => c is "boot" or "world" or "chat" or "commands"), "单人用例未知或不能合并");
        if (cases.Contains("commands")) return cases.Contains("chat") ? "chat-commands" : "commands";
        return cases.Contains("chat") ? "chat" : cases.Contains("world") ? "world" : "boot";
    }

    internal static bool IsVisual(string id) => id is "parse" or "confirm" or "layout" or "settings" or "reload" or "recovery" or "rejoin";
    private static bool IsInput(string id) => id is "drop" or "paste-text" or "paste-image" or "draft" or "multi" or "cancel";

    internal static bool HasMedia(string driver) => driver is "media" or "gif" or "commands" or "chat-commands";

    private static string RunId(string dir)
    {
        string run = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir));
        Require(Regex.IsMatch(run, @"\A" + ClientLog.Run + @"\z"), "单人运行编号无效");
        return run;
    }

    public static Task<ClientFixtures> PrepareAsync(string evidenceDir, string[] cases, CancellationToken ct) =>
        ClientFixtures.CreateAsync(evidenceDir, RunId(evidenceDir), DriverCase(cases), ct);

    public static void Collect(string evidenceDir, string[] cases)
    {
        string driver = DriverCase(cases), tag = RunId(evidenceDir)[^8..];
        string proof = Path.Combine(evidenceDir, "proof");
        CheckDirectory(evidenceDir);
        Directory.CreateDirectory(proof);
        CheckDirectory(proof);
        Require(!Directory.EnumerateFileSystemEntries(proof).Any(), "本轮证据目录不是空目录");

        void Save(string name, byte[] bytes)
        {
            using var output = new FileStream(Path.Combine(proof, name), FileMode.CreateNew, FileAccess.Write);
            output.Write(bytes);
        }

        // Preserve partial observations for failed attempts. Replay requires every applicable file.
        void Copy(params string[] names)
        {
            foreach (string name in names)
                if (File.Exists(Path.Combine(evidenceDir, name)))
                    Save(name, Bytes(evidenceDir, name));
        }

        Save("cases.json", JsonSerializer.SerializeToUtf8Bytes(cases));
        string logName = $"smoke-{driver}.log";
        if (File.Exists(Path.Combine(evidenceDir, logName)))
        {
            string raw = Encoding.UTF8.GetString(Bytes(evidenceDir, logName, 16 * 1024 * 1024));
            string clean = IsVisual(driver) || IsInput(driver) ? Lifecycle(raw, driver) : ClientLog.Extract(raw);
            if (driver == "attachment" && File.Exists(Path.Combine(evidenceDir, $"input {tag}, upload.png")))
                clean += "INVALID\n";
            Save(logName, Encoding.UTF8.GetBytes(clean));
        }

        if (IsInput(driver)) Copy(InputCases.Files(driver));
        else if (IsVisual(driver))
        {
            Copy("visual.csv", "requests.txt");
            Copy(VisualSteps(driver).Select(name => name + ".png").ToArray());
            if (driver == "settings" && File.Exists(Path.Combine(evidenceDir, "smoke-settings-restart.log")))
                Save("smoke-settings-restart.log", Encoding.UTF8.GetBytes(Lifecycle(Encoding.UTF8.GetString(
                    Bytes(evidenceDir, "smoke-settings-restart.log", 16 * 1024 * 1024)), "settings-restart")));
        }
        else if (driver == "history")
            Copy("config.json", "requests.json", "source-A.png", "source-B.png", "first.png", "second.png", "restored.png");
        else if (driver == "attachment")
            Copy("config.json", "source.sha256", "preserved-source.png", "uploaded.png", "cleared.png", "downloaded.png");
        else
        {
            Copy("boot.png");
            if (driver != "boot") Copy("world.png");
            if (driver is not ("boot" or "world")) Copy("chat.png");
            if (cases.Contains("chat")) Copy(ChatFrames.Concat(BookFrames).Select(name => name + ".png").ToArray());
            if (HasMedia(driver))
            {
                Copy("fixtures.json", "frames.csv");
                foreach (string asset in MediaFrames.Assets) Copy($"{tag}-{asset}");
                if (File.Exists(Path.Combine(proof, "frames.csv")))
                    Copy(Read(() => MediaFrames.PreviewNames(proof).ToArray()));
            }
        }
        // Only export the bounded failure fields, never a raw exception, chat message or local path.
        string Lifecycle(string raw, string role)
        {
            var lines = raw.ReplaceLineEndings("\n").Split('\n');
            var failure = lines.FirstOrDefault(line => line.Length <= 160 &&
                line.StartsWith($"VISUAL_FAILURE {RunId(evidenceDir)} {role} ", StringComparison.Ordinal) &&
                VisualFailure.IsMatch(line));
            if (failure != null) Save("visual-failure.txt", Encoding.ASCII.GetBytes(failure));
            return ClientLog.Extract(string.Join('\n', lines.Where(line => line.Contains("CHATIMAGE_RELEASE ") ||
                line.StartsWith("CHATIMAGE_TEST ", StringComparison.Ordinal))));
        }
    }

    private static readonly Regex VisualFailure = new(@"\AVISUAL_FAILURE " + ClientLog.Run +
        @" [a-z-]{1,24}(?: [0-9]{1,9}){5} (?:true|false) [A-Za-z0-9]{1,48}\z");

    public static void Verify(string evidenceDir, string releaseSha256, string[] cases, bool requireBookChecks = false) =>
        Replay(evidenceDir, releaseSha256, cases, null, requireBookChecks);

    public static void VerifyCase(string evidenceDir, string releaseSha256, string[] cases, string caseId,
        bool requireBookChecks = false)
    {
        Require(cases != null && cases.Contains(caseId), "用例不属于该单人会话");
        Replay(evidenceDir, releaseSha256, cases, caseId, requireBookChecks);
    }

    private static void Replay(string evidenceDir, string releaseSha256, string[] cases, string? only,
        bool requireBookChecks) => Read(() =>
    {
        string driver = DriverCase(cases), run = RunId(evidenceDir);
        string dir = Path.Combine(evidenceDir, "proof");
        CheckDirectory(evidenceDir);
        Require(releaseSha256 is { Length: 64 } && releaseSha256.All(char.IsAsciiHexDigitLower), "发布制品摘要无效");
        Require(Json(dir, "cases.json").EnumerateArray().Select(x => x.GetString()).SequenceEqual(cases),
            "证据所属用例与计划不符");
        if (IsVisual(driver) && File.Exists(Path.Combine(dir, "visual-failure.txt")))
        {
            string error = Text(dir, "visual-failure.txt", 160);
            Require(VisualFailure.IsMatch(error) && error.StartsWith($"VISUAL_FAILURE {run} {driver}"),
                "画面诊断记录与运行不符");
            string[] f = error.Split(' ');
            throw new InvalidDataException($"{f[2]} {f[9]}，剩余 {f[3]} 步，等待 {f[4]} tick，指针 ({f[5]},{f[6]})，命中 {f[7]} 帧");
        }
        var events = new ClientLog(dir, driver, run, releaseSha256);
        if (IsInput(driver))
        {
            events.End();
            InputCases.Verify(dir, driver, run);
        }
        else if (IsVisual(driver))
        {
            events.End();
            if (driver == "settings") new ClientLog(dir, "settings-restart", run, releaseSha256).End();
            VerifyVisual(dir, driver, run);
        }
        else if (driver is "history" or "attachment") VerifyCache(dir, driver, run, events);
        else VerifySteps(dir, driver, run, events, only, requireBookChecks);
        return true;
    });

    private static void VerifySteps(string dir, string driver, string run, ClientLog log, string? only,
        bool requireBookChecks)
    {
        var seen = new HashSet<string>();
        void Frame(string name)
        {
            var (pixels, width, height) = BootFrame.Decode(Bytes(dir, name + ".png"));
            Require(BootFrame.IsTitleScreen(pixels, width, height) == (name == "boot"), $"主菜单状态不符 {name}");
            for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            Require(seen.Add(MediaFrames.Digest(pixels)), $"重复使用游戏帧 {name}");
        }
        void Stage(int n) => log.Expect($"CHATIMAGE_TEST {run} stage {n}");

        log.Expect($"CHATIMAGE_BOOT {run} rendered");
        Frame("boot");
        if (driver == "boot") { log.End(); return; }
        if (only == "boot") return;
        Stage(1);
        Stage(16);
        log.Expect($"CHATIMAGE_WORLD {run} editable");
        Frame("world");
        if (driver == "world") { log.End(); return; }
        if (only == "world") return;
        Stage(2);
        log.Expect($"{ClientLog.Chat}chatimage-check-{run}");
        log.Expect($"CHATIMAGE_CHAT {run} editable sent=1 uploads=0");
        log.Expect(ClientLog.Help);
        Stage(3);
        Frame("chat");

        if (HasMedia(driver))
        {
            bool commands = driver is "commands" or "chat-commands";
            string prefix = log.MediaPrefix(run[^8..]);
            var boxes = MediaFrames.VerifyClient(dir, run[^8..], driver, only);
            for (int i = 0; i < MediaFrames.Assets.Length; i++)
            {
                string asset = MediaFrames.Assets[i];
                int stage = i == 0 ? 4 : 8;
                if (commands && i < 2)
                    log.Expect($"CHATIMAGE_COMMAND {run} {(i == 0 ? "send Demo" : "url")}");
                Stage(stage);
                string code = commands && i == 0 ? $"name=Demo,url={prefix}{asset}" :
                    commands && i == 1 ? $"url={prefix}{asset}" : $"url={prefix}{asset},name={asset}";
                log.Expect($"{ClientLog.Chat}[[CICode,{code}]]");
                log.Expect($"CHATIMAGE_BOX {stage} {boxes[i]}");
                Stage(5);
                Stage(6);
                log.Expect($"CHATIMAGE_BOX 6 {boxes[i]}");
                Stage(i == 2 ? 9 : 7);
            }
            if (driver == "chat-commands")
            {
                if (only == "commands") return;
                log.Expect($"CHATIMAGE_RESET {run} commands complete, input clean");
            }
        }

        if (driver is "chat" or "chat-commands")
        {
            Stage(10);
            if (log.Current == ClientLog.FilteredProbe) log.Expect(ClientLog.FilteredProbe);
            log.Expect($"CHATIMAGE_TEST {run} nested nsfw reflow history tooltip passed");
            for (int i = 11; i <= 15; i++) Stage(i);
            log.Expect($"CHATIMAGE_TEST {run} selection draft settings passed");
            foreach (string name in ChatFrames) Frame(name);
            if (requireBookChecks || log.Current == $"CHATIMAGE_TEST {run} stage 17" ||
                BookFrames.Any(name => File.Exists(Path.Combine(dir, name + ".png"))))
            {
                for (int i = 0; i < BookFrames.Length; i++)
                {
                    Stage(17 + i);
                    Frame(BookFrames[i]);
                }
                log.Expect($"CHATIMAGE_TEST {run} tellraw book show_text confirmation passed");
            }
        }
        log.End();
    }
}
