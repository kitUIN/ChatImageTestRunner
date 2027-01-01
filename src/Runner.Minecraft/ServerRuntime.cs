using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Runner.Minecraft;

public static partial class ServerRuntime
{
    internal const string ReleaseName = "ChatImage-release.jar";
    internal const string Bootstrap = "libraries/net/minecraftforge/forge/1.20.1-47.4.32/win_args.txt";
    public static IReadOnlyList<RuntimeFile> Files { get; }
    public static string LockSha256 { get; }

    static ServerRuntime()
    {
        using var resource = typeof(ServerRuntime).Assembly.GetManifestResourceStream(
            typeof(ServerRuntime), "server-1.20.1-win-x64.lock.json")!;
        using var reader = new StreamReader(resource);
        var bytes = Encoding.UTF8.GetBytes(reader.ReadToEnd().ReplaceLineEndings("\n"));
        Files = Array.AsReadOnly(JsonSerializer.Deserialize<RuntimeFile[]>(bytes)!);
        LockSha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    public static IReadOnlyDictionary<string, string> LocateSources(string projectRoot)
    {
        var dist = Path.GetFullPath(Path.Combine(projectRoot, "tests/.local/forge-dist/forge-1.20.1-47.4.32"));
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in Files)
        {
            string path = Path.Combine(dist, file.Path["server/".Length..]);
            if (File.Exists(path) && new FileInfo(path).Length == file.Size && Hash(path) == file.Sha256)
                result[file.Sha256] = path;
        }
        return result;
    }

    internal static string Hash(string path) => RuntimeFileIO.Hash(path);

    // A successful run keeps its proof, logs, mods, settings and world. Only the
    // disposable JVM scratch directory is owned by this cleanup operation.
    public static void CleanTemporaryFiles(string evidenceDir)
    {
        var run = new DirectoryInfo(evidenceDir);
        if (!ValidId(run.Name) || run.Parent?.Name != "instances") return;
        try
        {
            var temp = new DirectoryInfo(Path.Combine(run.FullName, "server", "tmp"));
            if (!temp.Exists) return;
            for (var dir = temp; dir != null; dir = dir.Parent)
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            temp.Delete(recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"本轮专服临时文件未清理：{e.Message}");
        }
    }

    public static async Task RunAsync(string runtimeRoot, string releaseJar, string sha256, string evidenceDir,
        string[] cases, bool eulaConfirmed, Action<string> progress, CancellationToken ct)
    {
        Require(cases is ["S01"] or ["S01", "S02"], "专服必须先执行 S01，S02 需要同一世界");
        var instance = ServerInstance.Create(runtimeRoot, releaseJar, sha256, evidenceDir, eulaConfirmed, ct);
        int marker = RandomNumberGenerator.GetInt32(1, (1 << 30) + 1);
        string? previousLevel = null;
        foreach (var id in cases)
        {
            ct.ThrowIfCancellationRequested();
            progress(id == "S01" ? "启动专服，核验端口与发布包并写入世界标记" : "重启同一专服，读回首次运行的世界标记");
            await using (var live = await LiveServer.OpenAsync(instance, id, previousLevel, ct))
                await live.CheckMarkerAsync(marker, ct);
            VerifyCase(evidenceDir, sha256, cases, id);
            previousLevel = ReadProof(evidenceDir, id).SavedLevel;
        }
    }

    public static async Task<LiveServer> StartAsync(string runtimeRoot, string releaseJar, string sha256,
        string evidenceDir, bool eulaConfirmed, CancellationToken ct)
    {
        var instance = ServerInstance.Create(runtimeRoot, releaseJar, sha256, evidenceDir, eulaConfirmed, ct);
        return await LiveServer.OpenAsync(instance, "network", null, ct);
    }

    internal static string SavedNetworkLevel(string evidenceDir) => ReadProof(evidenceDir, "network").SavedLevel;
}

internal sealed partial record ServerInstance(string Root, string Evidence, string Runtime, string World, int Port, string Sha256,
    bool BukkitOnly = false, bool ReleaseInstalled = true)
{
    public string Jar => Path.Combine(Root, BukkitOnly ? "plugins" : "mods", ServerRuntime.ReleaseName);
    public string Level => Path.Combine(Root, World, "level.dat");
    public string RunId => Path.GetFileName(Evidence);
    private string Properties => Path.Combine(Root, "server.properties");
    private string EulaPath => Path.Combine(Root, "eula.txt");
    private const string EphemeralConsent = "# Temporary, from local ChatImage Test Runner authorization\neula=true\n";

    public static ServerInstance Create(string runtimeRoot, string releaseJar, string sha256, string evidenceDir,
        bool eulaConfirmed, CancellationToken ct, bool installRelease = true)
    {
        var instance = CreateLocal(runtimeRoot, releaseJar, sha256, evidenceDir, eulaConfirmed, ct,
            installRelease: installRelease);
        var runs = Directory.GetParent(instance.Evidence);
        var store = runs?.Name == "instances" && runs.Parent != null ? new ServerJarStore(runs.Parent.FullName) : null;
        foreach (var file in ServerRuntime.Files)
        {
            ct.ThrowIfCancellationRequested();
            var relative = file.Path["server/".Length..];
            var target = Path.Combine(instance.Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var source = Path.Combine(instance.Runtime, file.Path);
            if (store == null) File.Copy(source, target);
            else store.Stage(source, target, relative);
        }
        return instance;
    }

    internal static ServerInstance CreateLocal(string runtimeRoot, string releaseJar, string sha256, string evidenceDir,
        bool eulaConfirmed, CancellationToken ct, bool bukkitOnly = false, bool installRelease = true)
    {
        if (!eulaConfirmed) throw new UnauthorizedAccessException("本机尚未确认 Minecraft 专服 EULA，已阻止开服");
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || RuntimeInformation.OSArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("Forge 专服目前需要 Windows x64");
        var evidence = Path.TrimEndingDirectorySeparator(Path.GetFullPath(evidenceDir));
        var root = Path.Combine(evidence, "server");
        ServerRuntime.Require(ServerRuntime.ValidDigest(sha256) && ServerRuntime.ValidId(Path.GetFileName(evidence))
            && !Directory.Exists(root) && !File.GetAttributes(evidence).HasFlag(FileAttributes.ReparsePoint),
            "需要新的专服实例和合法的运行编号");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.ExclusiveAddressUse = true;
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string world = "ci-world-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
        var instance = new ServerInstance(root, evidence, Path.GetFullPath(runtimeRoot), world, port, sha256, bukkitOnly,
            installRelease);
        Directory.CreateDirectory(Path.Combine(root, "tmp"));
        Directory.CreateDirectory(Path.Combine(root, "mods"));
        if (bukkitOnly) Directory.CreateDirectory(Path.Combine(root, "plugins"));
        if (installRelease) File.Copy(releaseJar, instance.Jar);
        // No existing instance, user preferences or remote messages can set the local EULA flag.
        using (var settings = new StreamWriter(File.Open(instance.Properties, FileMode.CreateNew), Encoding.ASCII))
        {
            settings.WriteLine($"server-ip=127.0.0.1\nserver-port={port}\nlevel-name={world}");
            settings.WriteLine("online-mode=false\nenable-query=false\nenable-rcon=false\nview-distance=3");
            // Slimes in a flat world can kill an idle test player during reconnect checks.
            settings.WriteLine("difficulty=peaceful\nsimulation-distance=3\nlevel-type=minecraft\\:flat\nspawn-protection=0");
            settings.WriteLine("""generator-settings={"biome":"minecraft:plains","layers":[{"block":"minecraft:bedrock","height":1},{"block":"minecraft:dirt","height":2},{"block":"minecraft:grass_block","height":1}],"structures":{}}""");
        }
        return instance;
    }

    // Write only in this freshly created, already authorised instance. Neither a manual
    // refusal nor a restored file can grant consent for a future process.
    internal void PrepareConsent()
    {
        using var file = File.Open(EulaPath, FileMode.CreateNew, FileAccess.Write);
        file.Write(Encoding.ASCII.GetBytes(EphemeralConsent));
    }

    internal void RemoveConsent()
    {
        if (File.Exists(EulaPath) && !File.GetAttributes(EulaPath).HasFlag(FileAttributes.ReparsePoint) &&
            File.ReadAllText(EulaPath) == EphemeralConsent)
            File.Delete(EulaPath);
    }

    public void CheckSettings()
    {
        CheckSettings(FaultDriverSha256 != null ? 2 : ReleaseInstalled ? 1 : 0);
        ValidateFaultDriver();
    }

    private string[] ReadSettings()
    {
        // After the JVM exits a Windows file handle can briefly deny reads.
        // Retry only sharing/lock violations, never a failed settings check.
        for (int delay = 50; ; delay *= 2)
        {
            try { return File.ReadAllLines(Properties, Encoding.Latin1); }
            catch (IOException e) when (delay <= 800 && e.HResult is
                unchecked((int)0x80070020) or unchecked((int)0x80070021))
            {
                Thread.Sleep(delay);
            }
        }
    }

    internal void CheckSettings(int expectedMods)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in ReadSettings())
        {
            if (line.Length == 0 || line.StartsWith('#')) continue;
            int split = line.IndexOf('=');
            ServerRuntime.Require(split > 0 && Regex.IsMatch(line[..split], @"\A[\w.-]+\z") &&
                !line.EndsWith('\\') && fields.TryAdd(line[..split], line[(split + 1)..]), "专服设置有歧义");
        }
        ServerRuntime.Require(fields.GetValueOrDefault("server-ip") == "127.0.0.1" &&
            fields.GetValueOrDefault("server-port") == Port.ToString() && fields.GetValueOrDefault("level-name") == World &&
            fields.GetValueOrDefault("enable-query") == "false" && fields.GetValueOrDefault("enable-rcon") == "false" &&
            fields.GetValueOrDefault("online-mode") == "false", "专服端口、世界或认证设置已改变");
        ServerRuntime.Require(fields.GetValueOrDefault("difficulty") == "peaceful", "测试专服难度应为和平");
        ServerRuntime.Require(Directory.GetFiles(Path.Combine(Root, "mods"), "*.jar").Length == expectedMods &&
            (ReleaseInstalled ? ServerRuntime.Hash(Jar) == Sha256 : !File.Exists(Jar)), "专服加载的 ChatImage 成品不匹配");
    }

    public ProcessStartInfo StartInfo(string phase, string? previousLevel, CancellationToken ct)
    {
        CheckSettings();
        ServerRuntime.Require(previousLevel == null ? !Directory.Exists(Path.Combine(Root, World)) :
            File.Exists(Level) && ServerRuntime.Hash(Level) == previousLevel, "未能找到上一轮保存的原世界");
        ServerRuntime.Require(File.ReadAllText(EulaPath) == EphemeralConsent,
            "本机专服授权已失效");
        foreach (var file in ServerRuntime.Files)
        {
            ct.ThrowIfCancellationRequested();
            var target = Path.Combine(Root, file.Path["server/".Length..]);
            ServerRuntime.Require(ServerRuntime.Hash(target) == file.Sha256, $"专服依赖校验失败 {file.Path}");
        }
        var start = JavaProcess(Path.Combine(Runtime, "java"), phase);
        start.ArgumentList.Add("@" + ServerRuntime.Bootstrap);
        start.ArgumentList.Add("nogui");
        return start;
    }

    internal ProcessStartInfo JavaProcess(string java, string phase, bool legacyClassLog = false)
    {
        var start = new ProcessStartInfo(Path.Combine(java, "bin/java.exe"))
        {
            WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        start.Environment.Clear();
        foreach (string key in new[] { "SystemRoot", "WINDIR", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "ProgramData",
                     "ProgramFiles", "USERNAME", "COMPUTERNAME", "PROCESSOR_ARCHITECTURE", "NUMBER_OF_PROCESSORS",
                     "OS", "SystemDrive" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        start.Environment["JAVA_HOME"] = java;
        start.Environment["PATH"] = Path.Combine(java, "bin") + Path.PathSeparator + Environment.SystemDirectory;
        start.Environment["TEMP"] = start.Environment["TMP"] = Path.Combine(Root, "tmp");
        foreach (var arg in new[] { "-Xmx1536m", "-Djava.io.tmpdir=tmp", "-Dfile.encoding=UTF-8",
                     "-Djava.net.preferIPv4Stack=true", legacyClassLog ? "-verbose:class" :
                         $"-Xlog:class+load=info:file=classes-{phase}.log" })
            start.ArgumentList.Add(arg);
        return start;
    }
}
