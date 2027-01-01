using System.Diagnostics;
using System.Text;

namespace Runner.Services;

public static class ProjectChanges
{
    // The controller needs only relative names. Never run Git in a worker or let
    // a reference become an option, pathspec, shell fragment or external diff.
    public static async Task<string[]> ReadAsync(string project, string revision, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(revision);
        var root = Path.GetFullPath(project);
        if (!Directory.Exists(Path.Combine(root, ".git")) && !File.Exists(Path.Combine(root, ".git")))
            throw new InvalidOperationException("请选择 Git 工程根目录");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var commit = (await Git("rev-parse", "--verify", "--end-of-options", revision + "^{commit}")).Trim();
        if (commit.Length is not (40 or 64) || !commit.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("无法解析指定的 Git 基线");
        var tracked = await Git("diff", "--name-only", "--no-ext-diff", "--no-textconv", "--no-renames", "-z", commit, "--");
        var untracked = await Git("ls-files", "--others", "--exclude-standard", "-z", "--");
        return (tracked + untracked).Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

        async Task<string> Git(params string[] args)
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(false, true)
            };
            start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
            start.Environment["GIT_NO_LAZY_FETCH"] = "1";
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            foreach (var arg in new[] { "-c", "core.fsmonitor=false" }.Concat(args)) start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new IOException("无法启动 Git");
            var text = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            try { await process.WaitForExitAsync(timeout.Token); }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                }
            }
            await Task.WhenAll(text, error);
            if (process.ExitCode != 0) throw new InvalidOperationException("读取 Git 变更失败，请检查工程和基线版本");
            return await text;
        }
    }
}
