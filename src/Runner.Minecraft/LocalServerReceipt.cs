using System.Text.Json;
using System.Text.Json.Serialization;
using static Runner.Minecraft.ServerRuntime;

namespace Runner.Minecraft;

public sealed partial record LocalServerProbe
{
    private static readonly JsonSerializerOptions ReceiptJson = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.Strict, AllowDuplicateProperties = false, WriteIndented = true,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, MaxDepth = 8,
        PropertyNameCaseInsensitive = false, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private sealed record Receipt(string Id, string Status, string Loader, string Minecraft, string LoaderVersion,
        bool Arclight, string? ModHash, string? PluginHash, BukkitCore? Bukkit, string? Addon, string? AddonHash,
        string? Challenge, string? InstallationHash, string? Control, Launch[] Launches);

    private sealed record Launch(int Round, int Pid, int Port, string Version, int Protocol, int Marker,
        string? PreviousLevel, string SavedLevel, bool PluginDisabled, int ExitCode, bool Signal, string? WorldId,
        bool? AddonLoaded, bool? PreventsChatReports, bool? AddonReloaded, ServerListener Listener, bool Released,
        string[] Classes, ChannelAudit? Channels, HybridCore.Observation? Hybrid = null);

    private bool HasSignal(bool loaded, bool reloaded, bool? preventsChatReports) => InstalledAddon == null ||
        loaded && (InstalledAddon.Name switch
        {
            "Styled Chat" => reloaded,
            "No Chat Reports" => preventsChatReports == true,
            "Fuji" => true,
            _ => false
        });

    /// <summary>
    /// Replay a completed receipt against the intended profile. This performs no file access:
    /// the controller only needs release and installation identities, never the worker's paths.
    /// </summary>
    public void VerifyReceipt(ReadOnlyMemory<byte> bytes, string status, string? challenge = null,
        string? expectedInstallation = null)
    {
        Require(bytes.Length is > 0 and <= 64 * 1024, "专服收据长度异常");
        Receipt receipt;
        try
        {
            receipt = JsonSerializer.Deserialize<Receipt>(bytes.Span, ReceiptJson)
                ?? throw new InvalidDataException("专服收据为空");
        }
        catch (JsonException e) { throw new InvalidDataException("专服收据格式无效", e); }

        CheckReceipt(receipt, status, challenge, expectedInstallation);
    }

    private void CheckReceipt(Receipt receipt, string status, string? challenge, string? expectedInstallation)
    {
        CheckProfile();
        Require(ValidId(receipt.Id) && receipt.Control == Control && status is "PASS" or "PARTIAL" && receipt.Status == status &&
            receipt.Challenge == challenge && (challenge == null || challenge.Length > 0) &&
            (receipt.InstallationHash == null || ValidDigest(receipt.InstallationHash)) &&
            (expectedInstallation == null || receipt.InstallationHash == expectedInstallation), "专服收据与当前尝试或安装不符");
        Require(receipt.Loader == Loader && receipt.Minecraft == Minecraft && receipt.LoaderVersion == LoaderVersion &&
            receipt.Arclight == Arclight && ValidDigest(ModHash) && receipt.ModHash == InstalledModHash &&
            receipt.PluginHash == PluginHash &&
            receipt.Bukkit == Bukkit && (Bukkit == null || ValidDigest(Bukkit.CoreHash) && ValidDigest(Bukkit.UpstreamHash)) &&
            receipt.Addon == InstalledAddon?.Name && receipt.AddonHash == InstalledAddon?.Sha256,
            "专服收据与所选版本或成品不符");
        Require(receipt.Launches is [not null, not null], "专服收据必须含两轮启动记录");
        var first = receipt.Launches[0];
        var second = receipt.Launches[1];
        Require(first.Round == 1 && second.Round == 2 && first.Pid != second.Pid && first.Port == second.Port &&
            first.Marker == second.Marker && first.WorldId == second.WorldId && first.PreviousLevel == null &&
            second.PreviousLevel == first.SavedLevel, "专服两轮启动、世界或标记不一致");

        foreach (var launch in receipt.Launches)
        {
            Require(launch.Pid > 0 && launch.Port is > 0 and <= 65535 &&
                launch.Listener == new ServerListener(launch.Pid, "127.0.0.1", launch.Port) &&
                launch.Version == StatusName && launch.Protocol == Protocol && launch.Marker is >= 1 and < (1 << 30) &&
                ValidDigest(launch.SavedLevel) && launch.ExitCode == 0 && launch.Released,
                "专服端口、协议、记分板、保存或退出证据无效");
            Require(launch.PluginDisabled == (PluginHash != null), "双装分支与插件自停状态不符");
            Require(Hybrid != null || launch.Hybrid == null, "非混合服不接受混合服观察器收据");
            if (Hybrid != null)
                Require(launch.Classes.Length == 0 && launch.Channels == null &&
                    (HybridPluginOnly ? Guid.TryParseExact(launch.WorldId, "D", out var world) && world != Guid.Empty :
                        launch.WorldId == null), "混合服证据类型或世界 UUID 无效");
            else if (Bukkit == null)
                Require(launch.Channels == null && launch.WorldId == null &&
                    (InstalledModHash == null ? launch.Classes.Length == 0 :
                        launch.Classes.SequenceEqual(ExpectedClasses(JavaMajor == 8))), "模组类来源与成品不符");
            else
                Require(launch.Classes.Length == 0 && launch.Channels != null &&
                    CheckChannels(launch.Channels, launch.Marker) == launch.WorldId, "插件频道或世界 UUID 无效");
            bool signal = Hybrid?.Verify(launch.Hybrid, PluginHash != null, HybridPluginOnly)
                ?? HasSignal(launch.AddonLoaded == true, launch.AddonReloaded == true, launch.PreventsChatReports);
            Require(launch.AddonLoaded.HasValue == (InstalledAddon != null) &&
                launch.AddonReloaded.HasValue == (InstalledAddon?.Name == "Styled Chat") &&
                (InstalledAddon?.Name == "No Chat Reports" || launch.PreventsChatReports == null) &&
                launch.Signal == signal, "模组或插件响应与证据不符");
        }
        Require((status == "PASS") == (first.Signal && second.Signal), "专服收据结论与信号不符");
    }
}
