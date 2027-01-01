using System.Text;
using System.Text.RegularExpressions;

namespace Runner.Testing;

public static partial class BootEvidence
{
    // Match the Java driver's run ID and allow only complete, machine-generated records.
    private const string Run = @"[0-9]{8}-[0-9]{6}-[0-9a-f]{8}";

    [GeneratedRegex(@"\A(?:CHATIMAGE_RELEASE " + Run + @" [0-9a-f]{64} 1\.20\.1 47\.4\.32 17" +
                    @"|CHATIMAGE_BOOT " + Run + " rendered|CHATIMAGE_TEST " + Run + @" (?:complete|failed))\z")]
    private static partial Regex BootRecord();

    public static string ExtractLog(string log)
    {
        if (log is null || log.Length > 16 * 1024 * 1024)
            throw new InvalidDataException("缺少客户端日志或日志过大");

        var result = new StringBuilder();
        foreach (var line in log.AsSpan().EnumerateLines())
        {
            if (BootRecord().IsMatch(line))
                result.Append(line).Append('\n');
            else if (line.StartsWith("CHATIMAGE_BOOT ") || line.StartsWith("CHATIMAGE_WORLD ") ||
                     line.StartsWith("CHATIMAGE_CHAT ") || line.StartsWith("CHATIMAGE_TEST ") ||
                     line.Contains("CHATIMAGE_RELEASE ", StringComparison.Ordinal))
            {
                // Redacting an unexpected step must not turn a failed run into a pass.
                result.Append("CHATIMAGE_TEST invalid\n");
            }

            if (result.Length > 65536)
                throw new InvalidDataException("客户端测试标记过多");
        }
        return result.ToString();
    }

    public static void Verify(string runId, string releaseSha256, int exitCode, string log, byte[] frame)
    {
        if (exitCode != 0)
            throw new InvalidDataException($"客户端退出码为 {exitCode}");
        if (runId is not { Length: 24 } || releaseSha256 is not { Length: 64 })
            throw new InvalidDataException("会话编号或发布制品摘要无效");

        var lines = ExtractLog(log).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var release = $"CHATIMAGE_RELEASE {runId} {releaseSha256} 1.20.1 47.4.32 17";
        if (lines.FirstOrDefault() != release)
            throw new InvalidDataException("缺少本次会话的发布制品或运行时版本证据");

        var boot = Array.IndexOf(lines, $"CHATIMAGE_BOOT {runId} rendered");
        var complete = Array.IndexOf(lines, $"CHATIMAGE_TEST {runId} complete");
        if (lines.Length != 3 || boot < 0 || complete <= boot)
            throw new InvalidDataException("启动步骤缺失、重复、顺序错误或测试未正常完成");

        BootFrame.Verify(frame);
    }
}
