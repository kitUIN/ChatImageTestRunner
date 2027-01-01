using System.Text.Json;
using System.Text.RegularExpressions;

namespace Runner.Services.Compatibility;

public sealed partial class MatrixDrivers
{
    private const int ReceiptLimit = 256 * 1024;
    private sealed record Binding(string Id, string ItemHash, string Challenge, string Fingerprint);
    private sealed record Proof(string File, string Sha256);
    private sealed record Receipt(Binding Binding, string Status, string[] JarHashes, string[] Checks,
        string[] Controls, Dictionary<string, Proof> Evidence, Session[]? Sessions = null);
    private sealed record Session(string Through, string World, int Port, bool Released, int ExitCode,
        int HandshakesA, int HandshakesB, int OwnedChannels, Transfer[] Transfers);
    private sealed record Transfer(string Sender, string Receiver, string Asset, string Source, string Cache,
        int Frames, int Cycles);

    private static Binding Bind(MatrixItem item, string challenge, string fingerprint)
    {
        Require(challenge is { Length: 32 } && challenge.All(char.IsAsciiHexDigitLower) && IsHash(fingerprint),
            "驱动租约或指纹无效");
        return new(item.Id, Digest(item), challenge, fingerprint);
    }

    private static Receipt Parse(ReadOnlyMemory<byte> bytes)
    {
        Require(bytes.Length is > 0 and <= ReceiptLimit, "驱动收据大小无效");
        try
        {
            return JsonSerializer.Deserialize<Receipt>(bytes.Span, CompatPlan.Json)
                ?? throw new InvalidDataException("驱动没有返回收据");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("驱动收据格式无效", e);
        }
    }

    public static void VerifyReceipt(MatrixItem item, string challenge, ReadOnlyMemory<byte> bytes, string status,
        string fingerprint) => Verify(Parse(bytes), item, Bind(item, challenge, fingerprint), status);

    private static void Verify(Receipt receipt, MatrixItem item, Binding binding, string status)
    {
        Require(item.Blocker == null && receipt.Binding == binding && receipt.JarHashes.Length > 0 &&
            receipt.JarHashes.SequenceEqual(item.JarHashes) && receipt.JarHashes.All(IsHash),
            "驱动收据与分项、环境、成品或租约不符");
        Require(receipt.Status == status && status is "PASS" or "PARTIAL", "驱动结果状态无效");
        bool Matches(string[] got, string[] expected) => got.Distinct().Count() == got.Length &&
            got.All(id => expected.Contains(id, StringComparer.Ordinal));
        Require(receipt.Checks.Length > 0 && Matches(receipt.Checks, item.Checks) &&
            Matches(receipt.Controls, item.Controls), "驱动收据包含范围外或重复的检查项");
        bool complete = receipt.Checks.Length == item.Checks.Length && receipt.Controls.Length == item.Controls.Length;
        Require(complete == (status == "PASS"), "驱动状态与检查项、对照组覆盖范围不符");

        var required = new HashSet<string>(["environment", "events", "exit", .. receipt.Checks, .. receipt.Controls]);
        if (item.Layer is "L2" or "L4") required.Add("frame");
        if (item.Case == "K16") VerifyK16(receipt, required);
        else if (item.Case == "network-full") VerifyNativeNetwork(receipt, item, required);
        else Require(receipt.Sessions == null, "此分项不能声明独立联机会话");
        Require(required.SetEquals(receipt.Evidence.Keys), "驱动证据索引不完整或含无关项");
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var proof in receipt.Evidence.Values)
        {
            if (proof == null || !IsHash(proof.Sha256) || proof.File.Length is 0 or > 240 ||
                proof.File.Equals("request.json", StringComparison.OrdinalIgnoreCase) ||
                proof.File.Equals("receipt.json", StringComparison.OrdinalIgnoreCase) ||
                proof.File.Split('/').Any(segment => !Regex.IsMatch(segment, @"\A[A-Za-z0-9_+-][A-Za-z0-9_.+-]*\z")
                    || segment.EndsWith('.')))
                throw new InvalidDataException("驱动证据路径或摘要无效");
            Require(files.TryAdd(proof.File, proof.Sha256) || files[proof.File] == proof.Sha256,
                "同一证据有多个不同摘要");
        }
        Require(receipt.Evidence["environment"].Sha256 != receipt.Evidence["events"].Sha256 &&
            (!required.Contains("frame") || receipt.Evidence["frame"].File.EndsWith(".png", StringComparison.OrdinalIgnoreCase)),
            "缺少独立的环境、事件或图形证据");
        Require(receipt.Controls.Select(key => receipt.Evidence[key].Sha256).Distinct().Count() == receipt.Controls.Length,
            "不同对照组不能共用同一份证据");
        if (item.Case == "K16" && complete)
            Require(receipt.Evidence["verified-N05"].Sha256 != receipt.Evidence["verified-R01"].Sha256,
                "独立重连会话不能复用首次传输证据");
        if (item.Case == "network-full")
        {
            var send = receipt.Evidence["verified-N06"];
            var recover = receipt.Evidence["verified-R01"];
            Require(send.Sha256 != recover.Sha256 && receipt.Evidence["R01"] == recover &&
                item.Checks[..^1].All(key => receipt.Evidence[key] == send),
                "原生断线恢复与首次传输须绑定独立的会话证据");
        }
    }

    private static void VerifyNativeNetwork(Receipt receipt, MatrixItem item, HashSet<string> required)
    {
        Require(item is { Kind: "native", Layer: "L4", Deployment: "mod" } && item.Client == item.PlanId &&
            item.Checks.SequenceEqual(["N01", "N02", "N03", "N04", "N05", "N06", "R01"]) &&
            receipt.Status == "PASS" && receipt.Sessions is { Length: 2 },
            "原生扩展联机需要 N06 和独立 R01");
        var worlds = new HashSet<string>();
        var publications = new HashSet<string>();
        for (int i = 0; i < 2; i++)
        {
            var session = receipt.Sessions![i];
            string through = i == 0 ? "N06" : "R01";
            if (session == null || session.Through != through || !IsHash(session.World) || !worlds.Add(session.World) ||
                session.Port is < 1 or > 65535 || !session.Released || session.ExitCode != 0 || session.OwnedChannels != 0 ||
                session.HandshakesA != (i == 0 ? 1 : 3) || session.HandshakesB != 1 ||
                session.Transfers?.Length != (i == 0 ? 7 : 2))
                throw new InvalidDataException("原生扩展联机的世界、端口、握手或传输数不符");
            required.Add("verified-" + through);
            for (int step = 0; step < session.Transfers.Length; step++)
            {
                var transfer = session.Transfers[step];
                bool reverse = i == 0 && step is >= 3 and <= 5;
                string asset = i == 1 || step == 6 ? "chunks.gif" :
                    (step % 3) switch { 0 => "chart.png", 1 => "loop.gif", _ => "chunks.gif" };
                int minimum = asset switch { "chart.png" => 1, "loop.gif" => 9, _ => 33 };
                Require(transfer != null && transfer.Asset == asset && transfer.Sender == (reverse ? "B" : "A") &&
                    transfer.Receiver == (reverse ? "A" : "B") && IsHash(transfer.Source) &&
                    transfer.Source == transfer.Cache && publications.Add(transfer.Source) && transfer.Frames >= minimum &&
                    (asset == "chart.png" ? transfer.Cycles == 0 : transfer.Cycles >= 2),
                    "原生扩展联机的传输方向、离线后首次收图、缓存或连续帧不符");
            }
        }
    }

    private static void VerifyK16(Receipt receipt, HashSet<string> required)
    {
        // K16 needs the six normal transmissions plus a separate reconnect session.
        // Raw captures and events stay on the worker, with digests in this receipt.
        var sessions = receipt.Sessions ?? [];
        bool full = receipt.Status == "PASS";
        Require(sessions.Length == (full ? 2 : 1) && (full ||
            receipt.Checks.ToHashSet().SetEquals(["N01", "N02", "N03", "N04", "N05"])),
            "K16 缺少独立的双向传输或重连会话");
        var worlds = new HashSet<Guid>();
        var publications = new HashSet<string>();
        string[] assets = ["chart.png", "loop.gif", "chunks.gif"];
        for (int i = 0; i < sessions.Length; ++i)
        {
            var session = sessions[i];
            string through = i == 0 ? "N05" : "R01";
            if (session == null || session.Through != through || !Guid.TryParseExact(session.World, "D", out var world) ||
                world == Guid.Empty || !worlds.Add(world) || session.Port is < 1 or > 65535 ||
                !session.Released || session.ExitCode != 0 || session.HandshakesA != (i == 0 ? 1 : 3) ||
                session.HandshakesB != 1 || session.OwnedChannels != 1 || session.Transfers.Length != (i == 0 ? 6 : 2))
                throw new InvalidDataException("K16 世界、频道、握手、退出或传输数量不符");
            required.Add("verified-" + through);
            for (int step = 0; step < session.Transfers.Length; ++step)
            {
                var transfer = session.Transfers[step];
                string asset = i == 0 ? assets[step % 3] : assets[2];
                int minimumFrames = asset switch { "chart.png" => 1, "loop.gif" => 9, _ => 33 };
                Require(transfer != null && transfer.Asset == asset && transfer.Sender == (step < 3 ? "A" : "B") &&
                    transfer.Receiver == (step < 3 ? "B" : "A") && IsHash(transfer.Source) &&
                    transfer.Source == transfer.Cache && publications.Add(transfer.Source) && transfer.Frames >= minimumFrames &&
                    (asset == "chart.png" ? transfer.Cycles == 0 : transfer.Cycles >= 2),
                    "K16 方向、素材、缓存或预览帧证据不符");
            }
        }
    }
}
