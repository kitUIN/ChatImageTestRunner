using System.Text.Json;
using static Runner.Minecraft.ServerRuntime;

namespace Runner.Minecraft;

public sealed partial record LocalServerProbe
{
    // Controls deliberately share the input fingerprint (including both candidates) but
    // have separate worlds. Receipts identify what was actually staged in each instance.
    private static readonly string[] Groups = ["G1", "G2", "G3"];
    private string? Control { get; init; }
    private string? InstalledModHash => Control == "G2" ? null : ModHash;
    private ServerAddon? InstalledAddon => Control == "G1" ? null : Addon;
    private sealed record Controls(string Status, string Challenge, string InstallationHash, Receipt[] Groups);

    internal static void CheckNoChatImage(string classLog)
    {
        bool observed = false;
        foreach (var line in File.ReadLines(classLog))
        {
            observed |= line.Contains("] java.lang.Object source: ", StringComparison.Ordinal);
            Require(!line.Contains("] io.github.kituin.chatimage.", StringComparison.Ordinal),
                "目标单装对照错误加载了 ChatImage");
        }
        Require(observed, "单装对照缺少有效的 JVM 类加载日志");
    }

    private void RequireControls(string challenge, string expectedInstallation)
    {
        Require(!Arclight && Bukkit == null && PluginHash == null && JavaMajor != 8 &&
            Addon != null && ValidDigest(Addon.Sha256) && ValidDigest(expectedInstallation) &&
            !string.IsNullOrEmpty(challenge), "K14 需要带目标模组的原生专服和本轮安装指纹");
    }

    /// <summary>Run ChatImage alone, the add-on alone, and both together on one worker.</summary>
    public async Task<string> RunControlsAsync(string dataDir, Func<bool> hasConsent, CancellationToken ct,
        string expectedInstallation, string challenge, bool dedicatedWorkspace = false, string? jarDataDir = null)
    {
        RequireControls(challenge, expectedInstallation);
        if (!hasConsent()) throw new UnauthorizedAccessException("本机尚未授权专服测试");
        ct.ThrowIfCancellationRequested();
        // Managed attempts already have an exclusive short directory per challenge.
        string directory = dedicatedWorkspace ? dataDir :
            Directory.CreateDirectory(Path.Combine(dataDir, "instances", $"K14-{Guid.NewGuid():N}")).FullName;
        var receipts = new List<Receipt>();
        var errors = new List<string>();
        foreach (var group in Groups)
        {
            ct.ThrowIfCancellationRequested();
            var probe = this with { Control = group };
            try
            {
                var path = await probe.RunAsync(directory, hasConsent, ct, expectedInstallation: expectedInstallation,
                    challenge: $"{challenge}.{group}", jarDataDir: jarDataDir ?? dataDir);
                var bytes = await File.ReadAllBytesAsync(path, ct);
                receipts.Add(JsonSerializer.Deserialize<Receipt>(bytes, ReceiptJson)
                    ?? throw new InvalidDataException("K14 分组收据为空"));
            }
            catch (Exception error) when (error.GetBaseException() is not (OperationCanceledException or
                UnauthorizedAccessException or OutOfMemoryException) && !ct.IsCancellationRequested)
            {
                // After an isolated baseline failure, keep the other controls for diagnosis.
                errors.Add($"{group} {error.Message}");
            }
        }
        if (errors.Count > 0) throw new InvalidDataException("K14 对照未通过，" + string.Join("，", errors));
        var status = receipts.All(x => x.Status == "PASS") ? "PASS" : "PARTIAL";
        var report = JsonSerializer.SerializeToUtf8Bytes(new Controls(status, challenge, expectedInstallation,
            receipts.ToArray()), ReceiptJson);
        VerifyControls(report, status, challenge, expectedInstallation);
        var result = Path.Combine(directory, "controls.json");
        await File.WriteAllBytesAsync(result, report, ct);
        return result;
    }

    public void VerifyControls(ReadOnlyMemory<byte> bytes, string status, string challenge, string expectedInstallation)
    {
        RequireControls(challenge, expectedInstallation);
        Require(bytes.Length is > 0 and <= 192 * 1024, "K14 对照收据长度异常");
        Controls controls;
        try
        {
            controls = JsonSerializer.Deserialize<Controls>(bytes.Span, ReceiptJson)
                ?? throw new InvalidDataException("K14 对照收据为空");
        }
        catch (JsonException error) { throw new InvalidDataException("K14 对照收据格式无效", error); }
        Require(status is "PASS" or "PARTIAL" && controls.Status == status &&
            controls.Challenge == challenge && controls.InstallationHash == expectedInstallation &&
            controls.Groups is [not null, not null, not null] &&
            controls.Groups.Select(x => x.Id).Distinct().Count() == Groups.Length,
            "K14 对照收据与当前尝试不符或缺少独立实例");
        for (int index = 0; index < Groups.Length; index++)
        {
            string group = Groups[index];
            var probe = this with { Control = group };
            var receipt = controls.Groups[index];
            probe.CheckReceipt(receipt, receipt.Status, $"{challenge}.{group}", expectedInstallation);
        }
        Require((status == "PASS") == controls.Groups.All(x => x.Status == "PASS"), "K14 分组状态与总状态不一致");
    }
}
