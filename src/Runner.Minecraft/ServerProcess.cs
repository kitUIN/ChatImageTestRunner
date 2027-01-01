using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Runner.Minecraft;

/// <summary>One owned Forge process. Only the local status, list, scoreboard and stop operations are exposed.</summary>
public sealed partial class LiveServer : IAsyncDisposable
{
    private readonly ServerInstance instance;
    private readonly string phase;
    private readonly string? previousLevel;
    private readonly Process process;
    private readonly IDisposable lifetime;
    private readonly Task capture;
    private readonly Channel<ServerObservation> responses = Channel.CreateUnbounded<ServerObservation>();
    private readonly List<ServerObservation> events = [];
    private readonly List<ServerMessage> messages = [];
    private volatile string? failure;
    private int sequence;
    private int? marker;
    private ServerVersion version = null!;
    private ServerListener listener = null!;
    private bool disposed;

    public int Port => instance.Port;
    public string World => instance.World;
    private string ClassLog => Path.Combine(instance.Root, $"classes-{phase}.log");

    private LiveServer(ServerInstance instance, string phase, string? previousLevel, CancellationToken ct)
    {
        this.instance = instance;
        this.phase = phase;
        this.previousLevel = previousLevel;
        var start = instance.StartInfo(phase, previousLevel, ct);
        ct.ThrowIfCancellationRequested();
        process = ProcessGuard.Start(start, out lifetime);
        capture = CaptureAsync();
    }

    internal static async Task<LiveServer> OpenAsync(ServerInstance instance, string phase,
        string? previousLevel, CancellationToken ct)
    {
        LiveServer? live = null;
        instance.PrepareConsent();
        try
        {
            live = new LiveServer(instance, phase, previousLevel, ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(4));
            for (int i = 0; i < 6; i++)
                live.events.Add(await live.NextAsync(0, timeout.Token));
            ServerRuntime.CheckStartup(live.events, instance.Port, instance.World);
            live.Check();
            live.listener = ServerEndpoint.Owner(live.process.Id, instance.Port);
            live.version = await ServerEndpoint.QueryAsync(instance.Port, timeout.Token);
            await live.WaitPlayersAsync([], timeout.Token);
            instance.CheckSettings();
            _ = instance.ReleaseInstalled ? ServerRuntime.ReadClasses(live.ClassLog, instance.Jar)
                : ServerRuntime.ReadEmptyClasses(live.ClassLog, instance.Jar);
            return live;
        }
        catch (Exception error)
        {
            if (live == null) instance.RemoveConsent();
            else await live.CloseProcessAsync();
            if (error is OperationCanceledException && !ct.IsCancellationRequested)
                throw new TimeoutException("专服启动或状态查询超时", error);
            throw;
        }
    }

    // R05 restarts this exact owned instance after a normal stop and a verified port release.
    public async Task<LiveServer> RestartNetworkAsync(CancellationToken ct)
    {
        ServerRuntime.Require(phase == "network" && instance.ReleaseInstalled && !disposed, "仅支持重启本轮联机专服一次");
        await DisposeAsync();
        return await OpenAsync(instance, "network-restart", ServerRuntime.SavedNetworkLevel(instance.Evidence), ct);
    }

    public void Check()
    {
        if (failure != null) throw new InvalidDataException(failure);
        if (disposed || process.HasExited) throw new InvalidDataException("专服异常退出");
    }

    private async Task CaptureAsync()
    {
        try
        {
            await using var output = new StreamWriter(Path.Combine(instance.Root, $"console-{phase}.log"),
                false, new UTF8Encoding(false)) { AutoFlush = true };
            async Task PumpAsync(StreamReader stream)
            {
                while (await stream.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    lock (output)
                    {
                        output.WriteLine(line);
                        Observe(Interlocked.Increment(ref sequence), line.TrimEnd());
                    }
                }
            }
            await Task.WhenAll(PumpAsync(process.StandardOutput), PumpAsync(process.StandardError)).ConfigureAwait(false);
        }
        catch
        {
            failure = "读取专服控制台失败";
            throw;
        }
        finally { responses.Writer.TryComplete(); }
    }

    private void Observe(int number, string line)
    {
        if (line.Contains("FATAL", StringComparison.Ordinal) ||
            line.Contains("Encountered an unexpected exception", StringComparison.Ordinal) ||
            (line.Contains("ServerLoginPacketListenerImpl", StringComparison.Ordinal) &&
             line.Contains("lost connection:", StringComparison.Ordinal)))
        {
            failure = "专服发生致命错误或玩家登录异常中断";
            responses.Writer.TryComplete();
            return;
        }
        var message = ParseLine(line);
        if (message == null) return;
        if (ServerRuntime.ReadChat(number, message) is { } chat)
        {
            if (messages.Count < 128) messages.Add(chat);
            else failure = "专服聊天事件过多";
            return;
        }
        responses.Writer.TryWrite(new ServerObservation(number, message));
    }

    internal static string? ParseLine(string line)
    {
        if (line.Contains("[cp.mo.mo.Launcher/MODLAUNCHER]: ModLauncher ", StringComparison.Ordinal) &&
            line.Contains(" starting: java version 17.0.12 by ", StringComparison.Ordinal))
            return ServerRuntime.Java;
        if (line.EndsWith("[ne.mi.co.ForgeMod/FORGEMOD]: " + ServerRuntime.Forge, StringComparison.Ordinal))
            return ServerRuntime.Forge;
        var match = Regex.Match(line,
            @"\A\[\d\d:\d\d:\d\d\] \[Server thread/(?:INFO|WARN)\] \[minecraft/(?:MinecraftServer|DedicatedServer)\]: (.*)\z");
        if (!match.Success) return null;
        string message = match.Groups[1].Value;
        if (message is ServerRuntime.Offline or "Stopping server" or "Saving worlds" or ServerRuntime.Saved ||
            message.StartsWith("Starting Minecraft server on ", StringComparison.Ordinal) ||
            message.StartsWith("Preparing level ", StringComparison.Ordinal) ||
            message.StartsWith("Done (", StringComparison.Ordinal) ||
            message.StartsWith("There are ", StringComparison.Ordinal) ||
            message.StartsWith("Created new objective ", StringComparison.Ordinal) ||
            message.StartsWith("Set [ci_world] ", StringComparison.Ordinal) ||
            message.StartsWith("Probe has ", StringComparison.Ordinal) ||
            message.StartsWith("[Not Secure] <ChatImage", StringComparison.Ordinal) ||
            message.StartsWith("<ChatImage", StringComparison.Ordinal))
            return message;
        return null;
    }

    private async Task<ServerObservation> NextAsync(int after, CancellationToken ct)
    {
        try
        {
            var observed = await responses.Reader.ReadAsync(ct);
            ServerRuntime.Require(observed.Line > after, "专服响应早于本次指令");
            return observed;
        }
        catch (ChannelClosedException)
        {
            throw new InvalidDataException(failure ?? "专服控制台在预期响应之前关闭");
        }
    }

    private async Task<ServerObservation> CommandAsync(string command, CancellationToken ct)
    {
        Check();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        int after = Volatile.Read(ref sequence);
        try
        {
            await process.StandardInput.WriteLineAsync(command.AsMemory(), timeout.Token);
            await process.StandardInput.FlushAsync(timeout.Token);
            return await NextAsync(after, timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("专服未及时响应控制台命令");
        }
    }

    public async Task WaitPlayersAsync(string[] names, CancellationToken ct)
    {
        ServerRuntime.Require(names.All(n => n is "ChatImageA" or "ChatImageB") &&
            names.Distinct().Count() == names.Length, "需要唯一的本地测试玩家名");
        var expected = names.Order(StringComparer.Ordinal).ToArray();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            while (true)
            {
                var observed = await CommandAsync("list", timeout.Token);
                if (ServerRuntime.Players(observed.Text).SequenceEqual(expected))
                {
                    events.Add(observed);
                    return;
                }
                if (names.Length == 0) throw new InvalidDataException("新专服已有玩家在线");
                await Task.Delay(250, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("专服在线玩家未达到预期");
        }
    }

    internal async Task CheckMarkerAsync(int value, CancellationToken ct)
    {
        marker = value;
        async Task Expect(string command, string expected)
        {
            var reply = await CommandAsync(command, ct);
            ServerRuntime.Require(reply.Text == expected, "专服记分板标记读写不一致");
            events.Add(reply);
        }
        if (phase == "S01")
        {
            await Expect("scoreboard objectives add ci_world dummy", "Created new objective [ci_world]");
            await Expect($"scoreboard players set Probe ci_world {value}", $"Set [ci_world] for Probe to {value}");
        }
        await Expect("scoreboard players get Probe ci_world", $"Probe has {value} [ci_world]");
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        try
        {
            Check();
            ServerEndpoint.Owner(process.Id, Port);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var stop = await CommandAsync("stop", timeout.Token);
            events.Add(stop);
            events.Add(await NextAsync(stop.Line, timeout.Token));
            events.Add(await NextAsync(events[^1].Line, timeout.Token));
            await process.WaitForExitAsync(timeout.Token);
            await capture.WaitAsync(timeout.Token);
            ServerRuntime.Require(process.ExitCode == 0 && failure == null && !responses.Reader.TryPeek(out _) &&
                stop.Text == "Stopping server" && events[^2].Text == "Saving worlds" && events[^1].Text == ServerRuntime.Saved &&
                ServerEndpoint.Released(Port), "专服未正常停服、保存世界或释放端口");
            var crashes = Path.Combine(instance.Root, "crash-reports");
            ServerRuntime.Require((!Directory.Exists(crashes) || !Directory.EnumerateFiles(crashes).Any()) &&
                File.Exists(instance.Level) && new FileInfo(instance.Level).Length > 0, "专服崩溃或缺少世界文件");
            instance.CheckSettings();
            var classes = instance.ReleaseInstalled ? ServerRuntime.ReadClasses(ClassLog, instance.Jar)
                : ServerRuntime.ReadEmptyClasses(ClassLog, instance.Jar);
            var proof = new ServerProof(instance.RunId, phase, World, Port, instance.Sha256, ServerRuntime.LockSha256,
                process.Id, listener, version, classes, marker, previousLevel, ServerRuntime.Hash(instance.Level),
                events.ToArray(), messages.ToArray(), process.ExitCode, true);
            ServerRuntime.SaveProof(instance.Evidence, proof);
        }
        catch (OperationCanceledException error)
        {
            throw new TimeoutException("专服停服超时", error);
        }
        finally { await CloseProcessAsync(); }
    }

    private async Task CloseProcessAsync()
    {
        disposed = true;
        try
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync();
            }
            await capture;
        }
        finally
        {
            lifetime.Dispose();
            process.Dispose();
            instance.RemoveConsent();
        }
    }
}
