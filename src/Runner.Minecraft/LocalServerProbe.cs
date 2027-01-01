using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using static Runner.Minecraft.ServerRuntime;

namespace Runner.Minecraft;

/// <summary>Local, explicitly selected server installation. Never deserialized from a controller task.</summary>
public sealed partial record LocalServerProbe(string Loader, string Minecraft, string LoaderVersion,
    string JavaHome, string Installation, string ModJar, string ModHash, bool Arclight = false,
    string? PluginJar = null, string? PluginHash = null, ServerAddon? Addon = null, BukkitCore? Bukkit = null,
    HybridCore? Hybrid = null, bool HybridPluginOnly = false)
{
    /// <summary>Select the pinned observer and the Bukkit artifact without installing a mod.</summary>
    public LocalServerProbe AsHybridPlugin()
    {
        Require(Hybrid != null && PluginJar != null && ValidDigest(PluginHash),
            "混合服插件单装需要已锁定的观察器与 Bukkit 成品");
        return this with { ModJar = PluginJar, ModHash = PluginHash!, PluginJar = null, PluginHash = null,
            HybridPluginOnly = true };
    }

    // Keep this matrix separate from the pinned 1.20.1 Worker runtime.
    public int Protocol => Minecraft switch
    {
        "1.16.5" => 754, "1.18" or "1.18.1" => 757, "1.18.2" => 758, "1.19" => 759,
        "1.19.1" or "1.19.2" => 760, "1.19.3" => 761, "1.19.4" => 762,
        "1.20" or "1.20.1" => 763, "1.20.2" => 764, "1.20.3" or "1.20.4" => 765,
        "1.20.5" or "1.20.6" => 766, "1.21" or "1.21.1" => 767, "1.21.2" or "1.21.3" => 768,
        "1.21.4" => 769, "1.21.5" => 770, "1.21.6" => 771, "1.21.7" or "1.21.8" => 772,
        "1.21.9" or "1.21.10" => 773, "26.1.2" => 775, "26.2" => 776, "26.3" => 777,
        "26.4" => 778, "26.4.1" => 779,
        _ => throw new NotSupportedException($"未登记 Minecraft {Minecraft} 的本地专服协议")
    };

    // The 1.18 cores advertised an unqualified name. Later Arclight branches
    // include their case-sensitive codename in the status response.
    public string StatusName => Hybrid != null ? Hybrid.StatusName : Bukkit != null ? $"{Bukkit.Name} {Minecraft}" :
        !Arclight ? Minecraft : Minecraft switch
        {
            "1.19.2" => $"forge arclight/Horn {Minecraft}",
            "1.19.3" => $"forge arclight/GreatHorn {Minecraft}",
            "1.19.4" => $"forge arclight/Executions {Minecraft}",
            "1.20.1" => $"forge arclight/Trials {Minecraft}",
            "1.20.2" => $"forge arclight/Net {Minecraft}",
            _ => $"forge arclight {Minecraft}"
        };

    public int JavaMajor => Protocol switch
    {
        754 when Loader == "forge" && (!Arclight || Hybrid != null) => 8,
        754 when Loader == "bukkit" && Bukkit?.Name == "Paper" => 16,
        754 when Loader != "fabric" => throw new NotSupportedException("尚无此 1.16.5 专服组合的驱动"),
        >= 775 => 25,
        >= 766 => 21,
        _ => 17
    };

    private void CheckProfile()
    {
        Require(!HybridPluginOnly || Hybrid != null && PluginHash == null, "混合服插件单装环境不符");
        Require(Hybrid != null ? Hybrid.Matches(this) && Addon == null && Bukkit == null :
            Bukkit == null ? (Loader is "forge" or "neoforge" or "fabric") && (!Arclight || Loader == "forge")
            : Loader == "bukkit" && Bukkit.Name is "Paper" or "Leaves" && !Arclight,
            "不支持此专服加载器或部署组合");
        Require(PluginHash == null || (Arclight || Hybrid != null) && ValidDigest(PluginHash),
            "仅支持的混合服可同时加载 Bukkit 插件");
        Require(JavaMajor != 8 || Addon == null, "旧版 Forge 专服只支持 ChatImage 单装");
        Require(Addon == null || !Arclight && Bukkit == null && ValidDigest(Addon.Sha256) &&
            (Addon.Name == "No Chat Reports" || Loader == "fabric" && Addon.Name is "Styled Chat" or "Fuji"),
            "不支持此第三方模组组合或摘要无效");
        Require(Regex.IsMatch(LoaderVersion, Bukkit == null ? @"\A\d+(?:\.\d+)+(?:-[\w.-]+)?\z" : @"\A#\d+\z"), "加载器版本无效");
    }

    internal void CheckInputs()
    {
        CheckProfile();
        Require((PluginJar == null) == (PluginHash == null), "未提供一致的 Bukkit 插件及其摘要");
        int java = JavaMajor;
        string release = java == 8 ? @"1\.8" : java.ToString();
        Require(File.Exists(Path.Combine(JavaHome, "bin/java.exe")) &&
            Regex.IsMatch(File.ReadAllText(Path.Combine(JavaHome, "release")), $"(?m)^JAVA_VERSION=\"{release}[.\"]"),
            $"此运行版本需要 Java {java}");
        Require(ValidDigest(ModHash) && Hash(ModJar) == ModHash, "待测模组与发行清单不一致");
        CheckExtras();
    }

    public async Task<string> RunAsync(string dataDir, Func<bool> hasConsent, CancellationToken ct,
        Action<string>? onCreated = null, string? expectedInstallation = null, string? challenge = null,
        string? jarDataDir = null)
    {
        if (!hasConsent()) throw new UnauthorizedAccessException("本机尚未授权专服测试");
        CheckInputs();
        string id = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";
        string evidence = Path.GetFullPath(Path.Combine(dataDir, "instances", id));
        Directory.CreateDirectory(evidence);
        string report = Path.Combine(evidence, "server-check.json");
        var launches = new List<Launch>();
        void Save(string status)
        {
            var receipt = new Receipt(id, status, Loader, Minecraft, LoaderVersion, Arclight, InstalledModHash, PluginHash,
                Bukkit, InstalledAddon?.Name, InstalledAddon?.Sha256, challenge, expectedInstallation, Control, launches.ToArray());
            var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, ReceiptJson);
            if (status is "PASS" or "PARTIAL") VerifyReceipt(bytes, status, challenge, expectedInstallation);
            File.WriteAllBytes(report + ".tmp", bytes);
            File.Move(report + ".tmp", report, true);
        }
        try
        {
            onCreated?.Invoke(report);
            var instance = ServerInstance.CreateLocal(Installation, ModJar, ModHash, evidence, true, ct, Bukkit != null || HybridPluginOnly,
                InstalledModHash != null);
            var jars = new ServerJarStore(jarDataDir ?? dataDir);
            var args = Stage(instance, jars, ct);
            if (expectedInstallation != null)
                Require(InstallationDigest(instance.Root, true, ct) == expectedInstallation,
                    "专服运行文件与预检不一致，请重新核对安装目录");
            else if (Hybrid != null) Hybrid.CheckLibraries(instance.Root, ct);
            int marker = RandomNumberGenerator.GetInt32(1, 1 << 30);
            Save("RUNNING");
            for (int round = 1; round <= 2; round++)
            {
                ct.ThrowIfCancellationRequested();
                if (!hasConsent()) throw new UnauthorizedAccessException("本机专服授权已撤销");
                string? previous = launches.LastOrDefault()?.SavedLevel;
                Require(previous == null ? !Directory.Exists(Path.Combine(instance.Root, instance.World)) :
                    File.Exists(instance.Level) && Hash(instance.Level) == previous, "世界存档与首次停服不符");
                if (HybridPluginOnly && previous != null)
                    Require(HybridCore.ReadWorldId(instance.Level) == launches[0].WorldId, "复启前世界 UUID 已改变");
                Console.Error.WriteLine($"{id} {Loader} {LoaderVersion} / MC {Minecraft} · {round}/2");
                launches.Add(await StartAsync(instance, args, round, marker, previous, hasConsent, ct));
                Require(launches[0].WorldId == launches[^1].WorldId, "复启后 Bukkit 世界 UUID 已变化");
                Save(round == 1 ? "RUNNING" : launches.All(x => x.Signal) ? "PASS" : "PARTIAL");
            }
            // Managed workspaces have their own archive and cleanup policy.
            if (jarDataDir == null && launches.All(x => x.Signal) && !ct.IsCancellationRequested)
            {
                if (Bukkit != null) jars.CompactExtracted(instance.Root);
                CleanTemporaryFiles(evidence);
            }
            return report;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Save("CANCELLED");
            throw;
        }
        catch (Exception error)
        {
            Save("FAIL");
            throw new InvalidOperationException($"本地专服验证未通过，实例 {id}。{error.Message}", error);
        }
    }

    private string[] Stage(ServerInstance instance, ServerJarStore jars, CancellationToken ct)
    {
        string root = instance.Root;
        var source = new DirectoryInfo(instance.Runtime);
        Require(source.Exists && !source.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                !new Uri(source.FullName).IsUnc, "需要可信的本机专服安装目录");
        void Copy(string relative, string? destination = null)
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(Path.Combine(source.FullName, relative));
            Require(file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint), $"缺少运行依赖 {relative}");
            var dst = Path.Combine(root, destination ?? relative);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            jars.Stage(file.FullName, dst, destination ?? relative);
        }
        void Tree(string name)
        {
            var dir = new DirectoryInfo(Path.Combine(source.FullName, name));
            Require(dir.Exists && !dir.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                    !root.StartsWith(dir.FullName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                $"运行依赖目录无效 {name}");
            foreach (var child in dir.EnumerateFileSystemInfos())
            {
                Require(!child.Attributes.HasFlag(FileAttributes.ReparsePoint), "专服依赖中不允许链接");
                var relative = Path.Combine(name, child.Name);
                if (child is DirectoryInfo) Tree(relative);
                else Copy(relative);
            }
        }

        if (Hybrid != null)
        {
            Tree("libraries");
            foreach (var file in Hybrid.Files(HybridPluginOnly)) Copy(file, HybridCore.StagedPath(file));
            if (PluginJar != null) File.Copy(PluginJar, Path.Combine(root, "plugins/ChatImage.jar"));
            Directory.CreateDirectory(Path.Combine(root, "plugins/bStats"));
            File.WriteAllText(Path.Combine(root, "plugins/bStats/config.yml"), "enabled: false\n");
            return ["-jar", "server.jar", "nogui"];
        }
        if (Bukkit != null)
        {
            Copy("server.jar");
            Copy($"cache/mojang_{Minecraft}.jar");
            File.Copy(Path.Combine(source.FullName, "CIChannelAudit.jar"), Path.Combine(root, "plugins/CIChannelAudit.jar"));
            Directory.CreateDirectory(Path.Combine(root, "plugins/bStats"));
            File.WriteAllText(Path.Combine(root, "plugins/bStats/config.yml"), "enabled: false\n");
            File.WriteAllText(Path.Combine(root, "paper.yml"), "timings:\n  enabled: false\n");
            return ["-DIReallyKnowWhatIAmDoingISwear=true", "-jar", "server.jar", "--nojline", "nogui"];
        }
        if (InstalledAddon is { } addon)
        {
            File.Copy(addon.Jar, Path.Combine(root, "mods", Path.GetFileName(addon.Jar)));
            if (addon.Name == "Fuji")
            {
                Directory.CreateDirectory(Path.Combine(root, "config/fuji"));
                File.WriteAllText(Path.Combine(root, "config/fuji/config.json"),
                    """{"modules":{"chat":{"enable":true,"style":{"enable":true}}}}""");
            }
        }
        if (Loader == "fabric")
        {
            Copy("server.jar");
            Tree("libraries");
            var api = new FileInfo(Path.Combine(source.FullName, "fabric-api.jar"));
            if (api.Exists)
            {
                Require(!api.Attributes.HasFlag(FileAttributes.ReparsePoint), "Fabric API 不允许链接");
                api.CopyTo(Path.Combine(root, "mods/fabric-api.jar"));
            }
            if (File.Exists(Path.Combine(source.FullName, "fabric-server-launch.jar")))
            {
                Copy("fabric-server-launch.jar");
                return ["-jar", "fabric-server-launch.jar", "nogui"];
            }
            // An offline Knot installation keeps the loader, intermediary, mixin and ASM JARs together.
            return ["-cp", "libraries/*;server.jar", "net.fabricmc.loader.impl.launch.knot.KnotServer", "nogui"];
        }
        Tree("libraries");
        if (JavaMajor == 8)
        {
            Copy(LegacyForge);
            Copy(LegacyServer);
            return ["-jar", LegacyForge, "nogui"];
        }
        if (Arclight)
        {
            Copy("server.jar");
            if (PluginJar != null)
            {
                Directory.CreateDirectory(Path.Combine(root, "plugins"));
                File.Copy(PluginJar, Path.Combine(root, "plugins/ChatImage.jar"));
            }
            return ["-jar", "server.jar", "nogui"];
        }
        Require(File.Exists(Path.Combine(root, BootstrapPath)), $"专服安装不完整，缺少 {BootstrapPath}");
        return ["@" + BootstrapPath, "nogui"];
    }

    private async Task<Launch> StartAsync(ServerInstance instance, string[] arguments, int round,
        int marker, string? previous, Func<bool> hasConsent, CancellationToken ct)
    {
        void CheckFiles()
        {
            int mods = !instance.BukkitOnly && instance.ReleaseInstalled ? 1 : 0;
            if (InstalledAddon != null) mods++;
            if (!HybridPluginOnly && Loader == "fabric" && File.Exists(Path.Combine(instance.Root, "mods/fabric-api.jar"))) mods++;
            instance.CheckSettings(mods);
            CheckExtras(instance.Root);
            if (PluginJar != null) Require(Hash(Path.Combine(instance.Root, "plugins/ChatImage.jar")) == PluginHash,
                "Bukkit 成品与清单不匹配");
        }
        CheckFiles();
        string phase = $"local-{round}";
        var start = instance.JavaProcess(Path.GetFullPath(JavaHome), phase, JavaMajor == 8);
        if (Protocol == 754) start.ArgumentList.Add("-Dlog4j2.formatMsgNoLookups=true");
        foreach (var arg in new[] { "-XX:ActiveProcessorCount=3", "-Djava.awt.headless=true", "-Duser.language=en",
                     "-Duser.country=US", "-Dterminal.jline=false", "-Dterminal.ansi=false" }.Concat(arguments))
            start.ArgumentList.Add(arg);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        using var process = new Process { StartInfo = start };
        bool started = false;
        ProbeConsole? output = null;
        if (!hasConsent()) throw new UnauthorizedAccessException("本机专服授权已撤销");
        instance.PrepareConsent();
        try
        {
            ct.ThrowIfCancellationRequested();
            started = process.Start();
            Require(started, "无法启动专服 JVM");
            using var guard = ProcessGuard.Attach(process);
            await using var errors = File.Create(Path.Combine(instance.Root, $"stderr-{round}.log"));
            var drain = process.StandardError.BaseStream.CopyToAsync(errors);
            string console = Path.Combine(instance.Root, $"console-{phase}.log");
            await using var log = new StreamWriter(console, false,
                new UTF8Encoding(false)) { AutoFlush = true };
            bool foundLoader = Bukkit != null, disabled = false, stopped = false, saved = false;
            bool addonLoaded = false, reloaded = false;
            string loaderLine = Loader switch
            {
                "fabric" when Hybrid != null => $"with Fabric Loader {LoaderVersion}",
                "fabric" => $"Loading Minecraft {Minecraft} with Fabric Loader {LoaderVersion}",
                "neoforge" => $"NeoForge mod loading, version {LoaderVersion}, for MC {Minecraft}",
                _ => $"Forge mod loading, version {LoaderVersion}, for MC {Minecraft}"
            };
            async Task Observe(string line)
            {
                await log.WriteLineAsync(line);
                Require(!line.Contains("Encountered an unexpected exception") && !line.Contains("/FATAL]"),
                    "专服发生致命错误，详见实例日志");
                foundLoader |= line.EndsWith(loaderLine, StringComparison.Ordinal) ||
                               line.Contains(loaderLine + " with MCP ", StringComparison.Ordinal);
                disabled |= line.Contains("ChatImage mod is already loaded. Disabling the Bukkit plugin");
                stopped |= line.EndsWith("Stopping server", StringComparison.Ordinal);
                saved |= stopped && line.EndsWith("Saving worlds", StringComparison.Ordinal);
                addonLoaded |= InstalledAddon?.Name switch
                {
                    "Styled Chat" => line.Contains("- styledchat "),
                    "No Chat Reports" => line.Contains("nochatreports", StringComparison.OrdinalIgnoreCase),
                    "Fuji" => line.Contains("modules ->") && line.Contains("chat.style"),
                    _ => false
                };
                reloaded |= line.Contains("Reloaded config", StringComparison.OrdinalIgnoreCase)
                    || line.Contains("Config reloaded", StringComparison.OrdinalIgnoreCase);
            }
            output = new ProbeConsole(process.StandardOutput,Observe,timeout.Token);
            Task Until(string fragment) => output.UntilAsync(fragment);
            async Task Send(string command)
            {
                await process.StandardInput.WriteLineAsync(command.AsMemory(), timeout.Token);
                await process.StandardInput.FlushAsync(timeout.Token);
            }
            await Until(")! For help, type \"help\"");
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            Require(foundLoader, "未确认指定加载器和游戏版本");
            Require(PluginJar == null || disabled, "双装时 Bukkit 插件未确认自动停用");
            // NeoForge prints Done before its first tick has installed the status response.
            // A real console reply is a readiness barrier. Never accept a different protocol.
            if (Bukkit == null)
            {
                await Send("list");
                await Until("There are 0 of a max of ");
            }
            var listener = ServerEndpoint.Owner(process.Id, instance.Port);
            ServerVersion version;
            try { version = await output.QueryAsync(instance.Port,StatusName,Protocol); }
            catch (OperationCanceledException e) when (!timeout.IsCancellationRequested)
            {
                throw new TimeoutException($"专服状态查询超时，等待 Minecraft {StatusName} 协议 {Protocol}",e);
            }
            if (Hybrid != null)
            {
                await Send("hycheck");
                await Until("HYEVIDENCE stage=QUERY ");
            }
            if (InstalledAddon?.Name == "Styled Chat")
            {
                reloaded = false;
                await Send("styledchat reload");
            }
            string objective = Bukkit == null ? "ci_world" : "ci_k15_probe";
            string player = Bukkit == null ? "Probe" : "ci_k15_key";
            if (round == 1)
            {
                await Send($"scoreboard objectives add {objective} dummy");
                await Until($"Created new objective [{objective}]");
                await Send($"scoreboard players set {player} {objective} {marker}");
                await Until($"Set [{objective}] for {player} to {marker}");
            }
            await Send($"scoreboard players get {player} {objective}");
            await Until($"{player} has {marker} [{objective}]");
            if (Bukkit != null)
            {
                await Send("ciobserve");
                await Until("CI_AUDIT_ready");
            }
            await Send("stop");
            await Until("");
            await process.WaitForExitAsync(timeout.Token);
            await drain.WaitAsync(timeout.Token);
            string crashes = Path.Combine(instance.Root, "crash-reports");
            Require(saved && process.ExitCode == 0 && ServerEndpoint.Released(instance.Port) &&
                    (!Directory.Exists(crashes) || !Directory.EnumerateFiles(crashes).Any()) &&
                    File.Exists(instance.Level) && new FileInfo(instance.Level).Length > 0, "专服未正常保存、退出或释放端口");
            CheckFiles();
            string classes = Path.Combine(instance.Root, $"classes-{phase}.log");
            string? worldId = null;
            string[] sources = [];
            ChannelAudit? channels = null;
            HybridCore.Observation? hybrid = null;
            if (Hybrid != null)
            {
                await log.DisposeAsync();
                hybrid = Hybrid.Inspect(File.ReadLines(console), PluginHash != null, HybridPluginOnly);
                if (HybridPluginOnly) worldId = HybridCore.ReadWorldId(instance.Level);
            }
            else if (!instance.ReleaseInstalled) CheckNoChatImage(classes);
            else if (Bukkit == null)
                sources = JavaMajor == 8 ? ReadLegacyClasses(console) : ReadClasses(classes, instance.Jar);
            else worldId = VerifyChannels(instance.Root, round, marker, out channels);
            bool signal = Hybrid?.Verify(hybrid, PluginHash != null, HybridPluginOnly)
                ?? HasSignal(addonLoaded, reloaded, version.PreventsChatReports);
            return new(round, process.Id, instance.Port, version.Name, version.Protocol, marker, previous,
                Hash(instance.Level), disabled, process.ExitCode, signal, worldId, InstalledAddon == null ? null : addonLoaded,
                InstalledAddon?.Name == "No Chat Reports" ? version.PreventsChatReports : null,
                InstalledAddon?.Name == "Styled Chat" ? reloaded : null, listener, true, sources, channels, hybrid);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("专服启动、标记读写或停服超时");
        }
        finally
        {
            try
            {
                if (started && !process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    await process.WaitForExitAsync();
                }
                if (output != null) await output.FinishAsync();
            }
            finally { instance.RemoveConsent(); }
        }
    }
}
