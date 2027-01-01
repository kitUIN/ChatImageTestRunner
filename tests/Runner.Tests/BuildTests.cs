using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Runner.Build;

namespace Runner.Tests;

public sealed class BuildTests : IDisposable
{
    private const string ReleaseFile = "ChatImage-2.0.0+1.20.1+forge.jar";
    private const string CorePath = "META-INF/jarjar/ChatImageCode-2.0.0.jar";
    private const string Core = "io/github/kituin/ChatImageCode/";
    private const string Mod = "io/github/kituin/chatimage/";
    private const string Driver = "chatimage/tests/";
    private static readonly string Key = new('a', 64);
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("Runner-Build-");
    public void Dispose() => root.Delete(true);

    [Fact]
    public async Task CancelledPreparationDoesNotReadOrCreateAnything()
    {
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ForgeBuild.PrepareAsync(root.FullName, root.FullName, null, stop.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ForgeBuild.BuildAsync(root.FullName, root.FullName, null, stop.Token));
        Assert.Empty(root.GetFileSystemInfos());
    }

    [Theory]
    [InlineData("release")]
    [InlineData("core")]
    [InlineData("jarjar")]
    [InlineData("target")]
    [InlineData("path")]
    [InlineData("duplicate")]
    [InlineData("embedded-driver")]
    public async Task RejectsInconsistentReleaseBeforeInvokingGradle(string error)
    {
        WriteRelease(error);
        var state = root.FullName + "-state";
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ForgeBuild.PrepareAsync(root.FullName, state, null, default));
        Assert.False(Directory.Exists(state));
    }

    [Fact]
    public async Task RefusesToBuildInsideTheSourceTree()
    {
        WriteRelease("");
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ForgeBuild.PrepareAsync(root.FullName, root.FullName, null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            ForgeBuild.BuildAsync(root.FullName, root.FullName, null, default));
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "build")));
    }

    [Fact]
    public void DriverFingerprintCoversEffectiveSourcesWrapperReleaseAndJdk()
    {
        WriteRelease("");
        var release = ForgeArtifacts.ReadRelease(root.FullName);
        const string module = "forge/forge-1.20/";
        const string drivers = "tests/drivers/";
        const string package = "src/main/java/chatimage/tests/";
        const string subscriber = "@Mod.EventBusSubscriber(modid = \"chatimage\", value = Dist.CLIENT)";
        void Save(string relative, string contents)
        {
            var file = Path.Combine(root.FullName, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, contents);
        }
        Save("jdk/release", "17");
        Save(module + "gradle.properties", "minecraft_version=1.20.1\nforge_version=47.2.5\n");
        Save(module + "settings.gradle", "");
        Save(module + "gradle/wrapper/gradle-wrapper.jar", "wrapper");
        Save(module + "gradle/wrapper/gradle-wrapper.properties", "distribution");
        foreach (var name in new[] { "build.gradle", "src/main/resources/pack.mcmeta", "src/main/resources/META-INF/mods.toml",
                     package + "ChatImageTest.java", package + "ChatImageNetwork.java", package + "ChatImageWire.java" })
            Save(drivers + "forge-release/" + name, name);
        Save(drivers + "forge-1.20/ChatImageSmoke.java", subscriber + "\nChatImage.CONFIG.gifRate");
        Save(drivers + "forge-1.20-cache/ChatImageCacheSmoke.java", subscriber + "\nsubscriber");

        DriverProject Snapshot(Release input) => DriverProject.Capture(root.FullName, input, Path.Combine(root.FullName, "jdk"), null);
        var boot = Snapshot(release);
        Assert.True(boot.BootOnly);
        Assert.Contains("Screenshot.takeScreenshot", Encoding.UTF8.GetString(boot.Files[package + "ChatImageSmoke.java"]));
        Assert.Equal("subscriber", Encoding.UTF8.GetString(boot.Files[package + "ChatImageCacheSmoke.java"]).Trim());
        Assert.Equal(boot.Key, Snapshot(release).Key);
        Assert.NotEqual(boot.Key, Snapshot(release with { Jar = [1, 2, 3] }).Key);
        Save(drivers + "forge-1.20/ChatImageSmoke.java", subscriber + "\nnew subscriber");
        var full = Snapshot(release);
        Assert.False(full.BootOnly);
        Assert.NotEqual(boot.Key, full.Key);
        Save(module + "gradle/wrapper/gradle-wrapper.jar", "changed wrapper");
        var wrapper = Snapshot(release);
        Assert.NotEqual(full.Key, wrapper.Key);
        Save("jdk/release", "17.0.1");
        Assert.NotEqual(wrapper.Key, Snapshot(release).Key);
        var baseline = Snapshot(release).Key;
        Save(drivers + "forge-release/" + package + "ChatImageVisual.java", "visual subscriber");
        var visual = Snapshot(release).Key;
        Assert.NotEqual(baseline, visual);
        Save(drivers + "forge-release/src/main/resources/chatimage-input.mixins.json", "{}");
        Assert.NotEqual(visual, Snapshot(release).Key);
    }

    [Theory]
    [InlineData("input_sha256")]
    [InlineData("release_sha256")]
    [InlineData("core_sha256")]
    [InlineData("sha256")]
    [InlineData("file")]
    [InlineData("tamper-driver")]
    [InlineData("tamper-release")]
    [InlineData("unmapped")]
    [InlineData("duplicate")]
    [InlineData("extra")]
    [InlineData("boot-only")]
    [InlineData("missing-probe")]
    [InlineData("wrong-mode")]
    public void RevalidatesEachCachedDigestAndJarContent(string error)
    {
        WriteRelease("");
        var release = ForgeArtifacts.ReadRelease(root.FullName);
        var cache = root.CreateSubdirectory("cache").FullName;
        File.WriteAllBytes(Path.Combine(cache, release.File), release.Jar);
        var driverPath = Path.Combine(cache, ForgeArtifacts.DriverName);
        var manifest = Path.Combine(cache, "driver.json");
        var driver = DriverJar("");
        var record = new Dictionary<string, string>
        {
            ["file"] = ForgeArtifacts.DriverName, ["input_sha256"] = Key, ["core_sha256"] = release.CoreSha256,
            ["release_sha256"] = release.Sha256, ["sha256"] = ForgeArtifacts.Hash(driver)
        };
        File.WriteAllBytes(driverPath, driver);
        File.WriteAllBytes(manifest, JsonSerializer.SerializeToUtf8Bytes(record));
        var good = ForgeBuild.VerifyCache(cache, Key, release);
        Assert.Equal(release.Sha256, good.ReleaseSha256);
        Assert.Equal(release.CoreSha256, good.CoreSha256);
        Assert.Equal(record["sha256"], good.DriverSha256);
        Assert.False(good.BootOnly);
        Assert.Matches("^[0-9a-f]{64}$", good.DriverSha256);

        if (error == "wrong-mode")
        {
            var mode = record.ToDictionary(item => item.Key, item => (object)item.Value);
            mode["boot_only"] = true;
            File.WriteAllBytes(manifest, JsonSerializer.SerializeToUtf8Bytes(mode));
            Assert.Throws<InvalidDataException>(() => ForgeBuild.VerifyCache(cache, Key, release));
            return;
        }
        if (error == "tamper-release") File.AppendAllText(good.ReleasePath, "x");
        else if (error == "tamper-driver") File.AppendAllText(good.DriverPath, "x");
        else if (record.ContainsKey(error)) record[error] = new string('0', 64);
        else
        {
            // A matching SHA-256 does not make an unremapped or contaminated jar usable.
            var invalid = DriverJar(error);
            File.WriteAllBytes(driverPath, invalid);
            record["sha256"] = ForgeArtifacts.Hash(invalid);
        }
        File.WriteAllBytes(manifest, JsonSerializer.SerializeToUtf8Bytes(record));
        Assert.Throws<InvalidDataException>(() => ForgeBuild.VerifyCache(cache, Key, release));
        if (error == "boot-only") Assert.True(ForgeBuild.VerifyCache(cache, Key, release, true).BootOnly);
    }

    [Fact]
    public void SourceVerificationRequiresTheSelectedInputsAndMavenCore()
    {
        WriteRelease("");
        var folder = Path.Combine(root.FullName, "ChatImage-jar");
        var release = ForgeArtifacts.ReadRelease(root.FullName, folder, Key);
        Assert.Throws<InvalidDataException>(() =>
            ForgeArtifacts.ReadRelease(root.FullName, folder, new string('b', 64)));
        Assert.Throws<InvalidDataException>(() => ForgeArtifacts.VerifySource(release, Key, root.FullName));
    }

    [Theory]
    [InlineData("direct", true)]
    [InlineData("delegated", true)]
    [InlineData("missing-entry", false)]
    [InlineData("missing-adapter", false)]
    [InlineData("missing-style", false)]
    [InlineData("missing-hover", false)]
    [InlineData("missing-parser", false)]
    public void SourceVerificationChecksTheCompleteHoverPath(string layout, bool valid)
    {
        using var mod = new ZipArchive(new MemoryStream(Jar(zip =>
        {
            string entry = layout switch
            {
                "direct" => "parseExact",
                "missing-entry" => "",
                _ => "imageHover"
            };
            Class(zip, Mod + "message/ComponentRewriter", "ComponentScanner " + entry);
            if (layout is not ("direct" or "missing-adapter"))
                Class(zip, Mod + "message/MinecraftMessages", "imageHover resolveHover " + Mod + "tool/ChatImageStyle");
            if (layout is not ("direct" or "missing-style"))
                Class(zip, Mod + "tool/ChatImageStyle", "withImage resolveHover " + Core + "ChatImageCode$Hover");
        })));
        using var core = new ZipArchive(new MemoryStream(Jar(zip =>
        {
            Class(zip, Core + "ChatImageCode", layout == "missing-parser" ? "" : "parseExact");
            if (layout is not ("direct" or "missing-hover"))
                Class(zip, Core + "ChatImageCode$Hover", "resolve parseExact");
        })));
        if (valid) ForgeArtifacts.VerifyHover(mod, core);
        else Assert.Throws<InvalidDataException>(() => ForgeArtifacts.VerifyHover(mod, core));
    }

    [Fact]
    public void SourceSnapshotIsIsolatedAndExcludesGeneratedFilesAndExistingReleases()
    {
        var source = root.CreateSubdirectory("source").FullName;
        var stage = Path.Combine(root.FullName, "stage");
        void Save(string name, string body)
        {
            var path = Path.Combine(source, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, body);
        }
        var inputs = new[]
        {
            "version.txt", "code_version.txt", "origin/src/A.java", "forge/origin/gradle.properties",
            ".idea/ModAliasState.xml", ".idea/ModMultiLoaders.xml", "tool/ModMultiVersionTool-1.5.7.jar",
            "forge/forge-1.20/support_version.txt", "forge/forge-1.20/gradle/wrapper/gradle-wrapper.jar"
        };
        foreach (var name in inputs) Save(name, name);
        var original = SourceProject.Snapshot(source, stage, default);
        Assert.Equal("tool/ModMultiVersionTool-1.5.7.jar", original.Tool);
        foreach (var name in inputs) Assert.Equal(name, File.ReadAllText(Path.Combine(stage, name)));
        foreach (var name in new[] { "forge/forge-1.20/src/A.java", "forge/forge-1.20/gradle.properties",
                     "origin/build/B.java", "forge/origin/.gradle/current", "ChatImage-jar/stale.jar", "tests/.local/X" })
            Save(name, "stale generated file");
        Assert.Equal(original, SourceProject.Snapshot(source, null, default));
        foreach (var name in inputs)
        {
            Save(name, "changed");
            Assert.NotEqual(original.InputSha256, SourceProject.Snapshot(source, null, default).InputSha256);
            Assert.Equal(name, File.ReadAllText(Path.Combine(stage, name)));
            Save(name, name);
        }
        Save("tool/ModMultiVersionTool-1.5.8.jar", "other");
        Assert.Throws<InvalidDataException>(() => SourceProject.Snapshot(source, null, default));
    }

    private void WriteRelease(string error)
    {
        File.WriteAllText(Path.Combine(root.FullName, "version.txt"), "2.0.0");
        File.WriteAllText(Path.Combine(root.FullName, "code_version.txt"), "2.0.0");
        var output = root.CreateSubdirectory("ChatImage-jar");
        var core = Jar(zip =>
        {
            foreach (var name in new[] { "MessageParser", "ImageMatch", "ParseOptions", "ChatImageConfig", "protocol/V2",
                         "protocol/Peer", "protocol/Frame", "protocol/Transfer", "protocol/ChunkCompression", "protocol/AttachmentStore" })
                Class(zip, Core + name);
            Class(zip, "chatimage/okhttp3/Client");
        });
        var release = Jar(zip =>
        {
            Write(zip, "META-INF/mods.toml", "[[mods]]\nmodId=\"chatimage\"\nversion=\"2.0.0\""u8);
            Write(zip, "META-INF/MANIFEST.MF", "Implementation-Version: 2.0.0+1.20.1+forge\nMixinConfigs: chatimage.mixins.json\n"u8);
            Write(zip, "chatimage.mixins.json", """{"package":"io.github.kituin.chatimage.mixin"}"""u8);
            Write(zip, "chatimage.refmap.json", "{}"u8);
            Class(zip, Mod + "ChatImage", "ChatImagePacket stopServer");
            Class(zip, Mod + "network/ChatImagePacket", Core + "protocol/V2 serverReceive clientReceive");
            Write(zip, "META-INF/jarjar/metadata.json", JsonSerializer.SerializeToUtf8Bytes(new
            {
                jars = new[] { new { path = CorePath, identifier = new { group = "io.github.kituin", artifact = "ChatImageCode" },
                    version = new { artifactVersion = error == "jarjar" ? "1.0.0" : "2.0.0" } } }
            }));
            Write(zip, CorePath, core);
            if (error == "duplicate") Write(zip, CorePath, core);
            if (error == "embedded-driver") Class(zip, Driver + "ChatImageTest");
        });
        File.WriteAllBytes(Path.Combine(output.CreateSubdirectory("2.0.0").FullName, ReleaseFile), release);
        var manifest = new
        {
            version = "2.0.0", protocol = 2,
            core_sha256 = error == "core" ? Key : ForgeArtifacts.Hash(core),
            targets = new Dictionary<string, object> { ["forge-1.20"] = new
            {
                file = (error == "path" ? "../" : "forge/") + ReleaseFile,
                minecraft = error == "target" ? "1.20.2" : "1.20.1", input_sha256 = Key,
                sha256 = error == "release" ? Key : ForgeArtifacts.Hash(release)
            } }
        };
        File.WriteAllBytes(Path.Combine(output.FullName, "ChatImage-2.0.0-builds.json"), JsonSerializer.SerializeToUtf8Bytes(manifest));
    }

    [Fact]
    public void BookChecksArePinnedToTheCompiledChatSubscriber()
    {
        const string marker = "tellraw book show_text confirmation passed";
        Assert.False(ForgeArtifacts.RequiresBookChecks(DriverJar("")));
        var book = Jar(zip => Class(zip, Driver + "ChatImageSmoke", marker));
        Assert.True(ForgeArtifacts.RequiresBookChecks(book));
        var unrelated = Jar(zip =>
        {
            Class(zip, Driver + "ChatImageSmoke", "selection draft settings passed");
            Class(zip, Driver + "ChatImageNetwork", marker);
        });
        Assert.False(ForgeArtifacts.RequiresBookChecks(unrelated));
    }

    private static byte[] DriverJar(string error) => Jar(zip =>
    {
        Write(zip, "META-INF/mods.toml", "[[mods]]\nmodId=\"chatimage_test\""u8);
        Write(zip, "pack.mcmeta", """{"pack":{}}"""u8);
        Class(zip, Driver + "ChatImageTest", "CHATIMAGE_EXPECTED_SHA256 CHATIMAGE_RELEASE smoke-boot smoke-world " +
            "smoke-chat smoke-commands smoke-chat-commands smoke-media smoke-gif smoke-history smoke-attachment network-A network-B");
        Class(zip, Driver + "ChatImageNetwork", "CHATIMAGE_JOIN CHATIMAGE_SUITE R01");
        Class(zip, Driver + "ChatImageWire", "events.jsonl CHATIMAGE_LEASE CHATIMAGE_WORLD");
        Class(zip, Driver + "ChatImageSmoke", "m_91087_ CHATIMAGE_BOOT CHATIMAGE_TEST " +
            (error == "boot-only" ? "" : "CHATIMAGE_WORLD CHATIMAGE_CHAT"));
        if (error is not ("boot-only" or "missing-probe"))
            Class(zip, Driver + "ChatImageSmoke$Probe", "CHATIMAGE_COMMAND CHATIMAGE_BOX");
        Class(zip, Driver + "ChatImageCacheSmoke", error == "unmapped" ? "getInstance" :
            "m_91087_ smoke-history smoke-attachment HISTORY_FRAME");
        if (error == "duplicate") Class(zip, Driver + "ChatImageWire");
        if (error == "extra") Class(zip, Mod + "ChatImage");
    });

    private static byte[] Jar(Action<ZipArchive> fill)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true)) fill(zip);
        return stream.ToArray();
    }

    // Tiny class-header fixtures exercise static inspection without invoking Java in unit tests.
    private static void Class(ZipArchive zip, string name, string symbols = "") =>
        Write(zip, name + ".class", [0xca, 0xfe, 0xba, 0xbe, 0, 0, 0, 61, .. Encoding.UTF8.GetBytes(name + " " + symbols)]);

    private static void Write(ZipArchive zip, string name, ReadOnlySpan<byte> value)
    {
        using var entry = zip.CreateEntry(name).Open();
        entry.Write(value);
    }
}
