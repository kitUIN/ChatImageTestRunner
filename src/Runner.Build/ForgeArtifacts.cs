using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Runner.Build;

internal sealed record Release(string File, byte[] Jar, string Sha256, byte[] Core, string CoreSha256, byte[] ConfigClass);

internal static class ForgeArtifacts
{
    internal const string DriverName = "chatimage-test-forge-1.20.1.jar";
    private const string Mod = "io/github/kituin/chatimage/";
    private const string Core = "io/github/kituin/ChatImageCode/";
    private const string Tests = "chatimage/tests/";
    private const string Metadata = "META-INF/mods.toml";

    internal static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    internal static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    internal static void NoLink(string path)
    {
        if (Directory.Exists(path) || File.Exists(path))
            Require(!File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint), $"制品路径不允许符号链接 {path}。");
    }

    internal static JsonElement Json(byte[] data)
    {
        try
        {
            using var doc = JsonDocument.Parse(data, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return doc.RootElement.Clone();
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("制品清单 JSON 无效或含重复字段。", e);
        }
    }

    internal static string Version(string root, string file)
    {
        var version = File.ReadAllText(Path.Combine(root, file)).Trim();
        Require(Regex.IsMatch(version, @"\A[0-9]+(?:\.[0-9]+)+(?:[.-][a-zA-Z0-9._-]+)?\z"), $"{file} 版本号无效。");
        return version;
    }

    // The selected project's assembled builds.json is the trust anchor. Never mix in a
    // later Maven publication or a successful test report for a different release.
    internal static Release ReadRelease(string root, string? sourceCache = null, string? expectedInput = null)
    {
        var version = Version(root, "version.txt");
        var code = Version(root, "code_version.txt");
        var folder = sourceCache ?? Path.Combine(root, "ChatImage-jar");
        var manifestPath = Path.Combine(folder, $"ChatImage-{version}-builds.json");
        NoLink(folder);
        NoLink(manifestPath);
        var manifest = Json(File.ReadAllBytes(manifestPath));
        var target = manifest.GetProperty("targets").GetProperty("forge-1.20");
        var release = $"{version}+1.20.1+forge";
        var file = $"ChatImage-{release}.jar";
        Require(manifest.GetProperty("version").GetString() == version &&
                (manifest.TryGetProperty("code_version", out var coreVersion) ? coreVersion.GetString() : version) == code &&
                manifest.GetProperty("protocol").GetInt32() == 2 &&
                target.GetProperty("minecraft").GetString() == "1.20.1" &&
                target.GetProperty("file").GetString() == "forge/" + file &&
                Regex.IsMatch(target.GetProperty("input_sha256").GetString() ?? "", @"\A[0-9a-f]{64}\z") &&
                (expectedInput is null || target.GetProperty("input_sha256").GetString() == expectedInput),
                "Forge 1.20.1 发行清单与项目版本、文件名或目标不匹配。");

        var jarPath = Path.Combine(folder, version, file);
        NoLink(Path.Combine(folder, version));
        NoLink(jarPath);
        var data = File.ReadAllBytes(jarPath);
        var sha = Hash(data);
        Require(sha == target.GetProperty("sha256").GetString(), $"{file} SHA-256 与发行清单不一致。");
        using var jar = Open(data);
        var names = Files(jar);
        Require(!names.Any(IsCoreOrTest), "发行包混入了测试驱动或展开的核心库。");
        var toml = Text(jar, Metadata);
        var modVersion = TomlField(toml, "version");
        Require(TomlField(toml, "modId") == "chatimage" &&
                (modVersion == version || modVersion == release), "发行包的 Forge 模组标识或版本无效。");
        var attributes = Text(jar, "META-INF/MANIFEST.MF").Split(['\r', '\n']);
        Require(attributes.Contains("Implementation-Version: " + release) &&
                attributes.Contains("MixinConfigs: chatimage.mixins.json"), "Forge 发布版本或 Mixin 注册错误。");
        Require(Json(Read(jar, "chatimage.mixins.json")).GetProperty("package").GetString() ==
                "io.github.kituin.chatimage.mixin", "Mixin 包名错误。");
        Json(Read(jar, "chatimage.refmap.json"));
        Class(jar, Mod + "ChatImage", "ChatImagePacket", "stopServer");
        Class(jar, Mod + "network/ChatImagePacket", Core + "protocol/V2", "serverReceive", "clientReceive");

        var path = $"META-INF/jarjar/ChatImageCode-{code}.jar";
        var dependencies = Json(Read(jar, "META-INF/jarjar/metadata.json")).GetProperty("jars").EnumerateArray();
        var declarations = dependencies.Where(item => item.GetProperty("path").GetString() == path ||
                                      item.GetProperty("identifier").GetProperty("artifact").GetString() == "ChatImageCode").ToArray();
        Require(declarations.Length == 1 &&
                declarations[0].GetProperty("identifier").GetProperty("group").GetString() == "io.github.kituin" &&
                declarations[0].GetProperty("identifier").GetProperty("artifact").GetString() == "ChatImageCode" &&
                declarations[0].GetProperty("version").GetProperty("artifactVersion").GetString() == code &&
                declarations[0].GetProperty("path").GetString() == path, "JarJar 核心库声明缺失、重复或版本错误。");
        foreach (var other in names.Where(n => n.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) && n != path))
        {
            using var dependency = Open(Read(jar, other));
            Require(!other.Contains("ChatImageCode", StringComparison.OrdinalIgnoreCase) && !Files(dependency).Any(IsCoreOrTest),
                    $"额外依赖中包含核心库或驱动 {other}。");
        }
        var core = Read(jar, path);
        var coreSha = Hash(core);
        Require(coreSha == manifest.GetProperty("core_sha256").GetString(), "内嵌 ChatImageCode SHA-256 与发行清单不一致。");
        using var library = Open(core);
        var entries = Files(library);
        Require(entries.Any(n => n.StartsWith("chatimage/okhttp3/", StringComparison.Ordinal)) &&
                !entries.Any(n => n.StartsWith(Tests, StringComparison.Ordinal)), "ChatImageCode 打包内容无效。");
        foreach (var name in new[] { "MessageParser", "ImageMatch", "ParseOptions", "protocol/V2", "protocol/Peer",
                     "protocol/Frame", "protocol/Transfer", "protocol/ChunkCompression", "protocol/AttachmentStore" })
            Class(library, Core + name);
        return new(file, data, sha, core, coreSha, Class(library, Core + "ChatImageConfig"));
    }

    // Only a source build has a matching template snapshot available. An assembled
    // release is pinned to its own manifest, including its original core.
    internal static void VerifySource(Release release, string coreSha, string root)
    {
        Require(coreSha == release.CoreSha256, "成品中内嵌的 ChatImageCode 与本地 Maven 核心库 SHA-256 不一致。");
        using var jar = Open(release.Jar);
        using var library = Open(release.Core);
        CheckProtocol(jar, Mod);
        CheckProtocol(library, Core);

        string resources = Path.Combine(root, "origin/src/main/resources");
        Require(Read(jar, "logo.png").AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(resources, "logo.png"))),
            "Forge 成品中的图标与模板不一致。");
        foreach (var locale in new[] { "en_us", "zh_cn", "zh_tw", "ko_kr" })
        {
            var path = $"assets/chatimage/lang/{locale}.json";
            Require(JsonElement.DeepEquals(Json(Read(jar, path)), Json(File.ReadAllBytes(Path.Combine(resources, path)))),
                $"Forge 成品中的 {locale} 翻译与模板不一致。");
        }

        var mixins = Json(Read(jar, "chatimage.mixins.json"));
        var clients = mixins.GetProperty("client").EnumerateArray().Select(m => m.GetString()).ToHashSet();
        foreach (var required in new[] { "ChatComponentMixin", "ClipboardMixin", "CommandSuggestionMixin",
                     "EditBoxAccessor", "FileDragMixin", "ScreenMixin", "OutgoingChatMixin" })
            Require(clients.Contains(required), $"Forge 成品缺少客户端 Mixin {required}。");
        foreach (var name in clients.Concat(mixins.GetProperty("mixins").EnumerateArray().Select(m => m.GetString())))
            Class(jar, Mod + "mixin/" + name);

        // ForgeGradle's development JAR still references Minecraft.getInstance by name.
        Class(jar, Mod + "ChatImage$ClientModEvents", "ChatImagePacket", "m_91087_");
        Class(jar, Mod + "paste/ChatDraft");
        Class(jar, Mod + "paste/DraftController", "ImageAccess$Draft");
        Class(jar, Mod + "mixin/EditBoxAccessor", "chatimage$anchor");
        Class(jar, Mod + "mixin/OutgoingChatMixin", "DraftController", "ChatDraft", "EditBoxAccessor");
        Class(jar, Mod + "mixin/ChatComponentMixin", "ModifyArg", "MinecraftMessages");
        VerifyHover(jar, library);
        Class(jar, Mod + "message/ComponentScanner$Cache", Core + "MessageParser");
        Class(jar, Mod + "command/ImageCommands", "imageCommand");
        Class(jar, Mod + "settings/SliderSetting");
        Class(jar, Mod + "preview/ImagePreview");
        Class(jar, Mod + "network/PacketBytes");
        Class(jar, Mod + "network/PlaySession");
        Class(jar, Mod + "network/ChatImagePacket", "PlaySession", "v2_c2s", "v2_s2c", "PacketBytes",
            "readAfterDiscriminator", "writeAfterDiscriminator");
    }

    // The original rewriter parsed tooltips directly. Current builds delegate to
    // the core's Hover cache. Verify the actual call path, including the embedded library.
    internal static void VerifyHover(ZipArchive jar, ZipArchive library)
    {
        var rewriter = Class(jar, Mod + "message/ComponentRewriter", "ComponentScanner");
        if (rewriter.AsSpan().IndexOf("imageHover"u8) >= 0)
        {
            Class(jar, Mod + "message/MinecraftMessages", "imageHover", Mod + "tool/ChatImageStyle", "resolveHover");
            Class(jar, Mod + "tool/ChatImageStyle", "resolveHover", "withImage", Core + "ChatImageCode$Hover");
            Class(library, Core + "ChatImageCode$Hover", "resolve", "parseExact");
        }
        else
            Require(rewriter.AsSpan().IndexOf("parseExact"u8) >= 0, "未发现组件重写器的图片悬浮解析入口。");
        Class(library, Core + "ChatImageCode", "parseExact");
    }

    private static void CheckProtocol(ZipArchive jar, string prefix)
    {
        const string legacy = "file_channel|first_networking|file_back|file_info|NetworkHelper|ServerBlockCache|" +
                              "ServerStorage|ClientTransfers|BChannelPacket|File(?:Back|Info)?Channel";
        foreach (var name in Files(jar).Where(n => n.StartsWith(prefix, StringComparison.Ordinal) &&
                                                   n.EndsWith(".class", StringComparison.Ordinal)))
            Require(!Regex.IsMatch(Encoding.Latin1.GetString(Class(jar, name[..^6])), legacy),
                $"成品中含有旧版网络协议 {name}。");
    }

    internal static bool RequiresBookChecks(byte[] data)
    {
        // Inspect the verified subscriber, which can differ from the current source tree.
        using var jar = Open(data);
        return Class(jar, Tests + "ChatImageSmoke").AsSpan()
            .IndexOf("tellraw book show_text confirmation passed"u8) >= 0;
    }

    internal static void VerifyDriver(byte[] data, bool bootOnly)
    {
        using var jar = Open(data);
        foreach (var name in Files(jar))
        {
            if (name is Metadata or "pack.mcmeta" or "META-INF/MANIFEST.MF" or "chatimage-input.mixins.json") continue;
            Require(Regex.IsMatch(name, @"\Achatimage/tests/(?:input/ChatImageInput(?:Vanilla|Awt)|ChatImage(?:Test|Smoke|CacheSmoke|Network|Wire|Trace|Capture|Visual|Input|InputPlugin|InputWire|Fault|FaultServer))(?:\$[\w$]+)?\.class\z"),
                    $"独立驱动中包含非预期文件 {name}。");
            Class(jar, name[..^6]);
        }
        Require(TomlField(Text(jar, Metadata), "modId") == "chatimage_test", "驱动模组标识错误。");
        Json(Read(jar, "pack.mcmeta")).GetProperty("pack");
        Class(jar, Tests + "ChatImageTest", "CHATIMAGE_EXPECTED_SHA256", "CHATIMAGE_RELEASE", "smoke-boot");
        Class(jar, Tests + "ChatImageNetwork");
        Class(jar, Tests + "ChatImageWire");
        // getInstance() must have its SRG name in a release-mode Forge client.
        Class(jar, Tests + "ChatImageSmoke", "m_91087_", "CHATIMAGE_BOOT", "CHATIMAGE_TEST");
        Class(jar, Tests + "ChatImageCacheSmoke", "m_91087_");
        if (bootOnly) return;
        Class(jar, Tests + "ChatImageTest", "smoke-world", "smoke-chat", "smoke-commands", "smoke-chat-commands",
            "smoke-media", "smoke-gif", "smoke-history", "smoke-attachment", "network-A", "network-B");
        Class(jar, Tests + "ChatImageSmoke", "CHATIMAGE_WORLD", "CHATIMAGE_CHAT");
        Class(jar, Tests + "ChatImageSmoke$Probe", "CHATIMAGE_COMMAND", "CHATIMAGE_BOX");
        Class(jar, Tests + "ChatImageCacheSmoke", "smoke-history", "smoke-attachment", "HISTORY_FRAME");
        Class(jar, Tests + "ChatImageNetwork", "CHATIMAGE_JOIN", "CHATIMAGE_SUITE", "R01");
        Class(jar, Tests + "ChatImageWire", "events.jsonl", "CHATIMAGE_LEASE", "CHATIMAGE_WORLD");
        // Keep earlier archives readable, but do not accept a partially upgraded subscriber set.
        if (Class(jar, Tests + "ChatImageTest").AsSpan().IndexOf("smoke-rejoin"u8) >= 0)
        {
            Class(jar, Tests + "ChatImageTest", "smoke-settings-restart", "smoke-paste-text", "R04", "R06", "R07");
            Class(jar, Tests + "ChatImageVisual", "m_91087_", "visual.csv");
            Class(jar, Tests + "ChatImageInput", "m_91087_", "input.json");
            Class(jar, Tests + "ChatImageNetwork", "R02", "R03", "R05");
            Class(jar, Tests + "ChatImageFault", "m_91087_", "R04", "R07");
            Class(jar, Tests + "ChatImageFaultServer", "R06");
            foreach (var helper in new[] { "ChatImageInputWire", "ChatImageInputPlugin",
                         "input/ChatImageInputVanilla", "input/ChatImageInputAwt" })
                Class(jar, Tests + helper);
            Require(Text(jar, "META-INF/MANIFEST.MF").Contains("MixinConfigs: chatimage-input.mixins.json") &&
                Json(Read(jar, "chatimage-input.mixins.json")).GetProperty("client").EnumerateArray()
                    .Select(item => item.GetString()).SequenceEqual(["ChatImageInputVanilla", "ChatImageInputAwt"]),
                "缺少测试专用的输入源配置。");
        }
    }

    private static bool IsCoreOrTest(string name) =>
        name.StartsWith(Core, StringComparison.Ordinal) || name.StartsWith("chatimage/", StringComparison.Ordinal);

    private static string TomlField(string toml, string key) =>
        Regex.Match(toml, $@"(?m)^{key}\s*=\s*""([^""]+)""").Groups[1].Value;

    internal static ZipArchive Open(byte[] data) => new(new MemoryStream(data, writable: false), ZipArchiveMode.Read);

    internal static HashSet<string> Files(ZipArchive jar)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in jar.Entries)
        {
            if (entry.Name.Length == 0) continue;
            var path = entry.FullName;
            Require(!path.Contains('\\') && !path.Split('/').Any(p => p is "" or "." or "..") && files.Add(path),
                    $"JAR 中有非法或重复的文件名 {path}。");
        }
        return files;
    }

    private static string Text(ZipArchive jar, string name) => Encoding.UTF8.GetString(Read(jar, name));

    internal static byte[] Read(ZipArchive jar, string name)
    {
        var entry = jar.GetEntry(name) ?? throw new InvalidDataException($"JAR 缺少 {name}。");
        Require(entry.Length is > 0 and <= 32 * 1024 * 1024, $"JAR 条目大小异常 {name}。");
        using var stream = entry.Open();
        var bytes = new byte[entry.Length];
        stream.ReadExactly(bytes);
        Require(stream.ReadByte() == -1, $"JAR 条目长度错误 {name}。");
        return bytes;
    }

    private static byte[] Class(ZipArchive jar, string name, params string[] symbols)
    {
        var body = Read(jar, name + ".class");
        Require(body is [0xca, 0xfe, 0xba, 0xbe, 0, 0, 0, >= 45 and <= 61, ..] &&
                body.AsSpan().IndexOf(Encoding.UTF8.GetBytes(name)) >= 0, $"无效或不兼容的 Java 类 {name}。");
        foreach (var symbol in symbols)
            Require(body.AsSpan().IndexOf(Encoding.UTF8.GetBytes(symbol)) >= 0, $"{name} 缺少符号 {symbol}。");
        return body;
    }
}
