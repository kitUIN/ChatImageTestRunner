using System.Text.Json;
using System.Text.RegularExpressions;
using Runner.Core;

namespace Runner.Services.Compatibility;

public sealed record K16Decision(string Id, string Status, string? Batch, string? EvidenceHash, string ClientHash);

/// <summary>Compare only the listed v1 batches against the explicitly selected K16 queue and product pins.</summary>
public sealed record K16History(ManagedPlan? Plan, K16Decision[] Decisions)
{
    public static K16History Compare(string source, string artifacts, IEnumerable<string> summaries)
    {
        var pins = Protocol.Decode<Dictionary<string, string>>(File.ReadAllText(artifacts));
        if (!pins.TryGetValue("Bukkit", out string? serverHash) || !pins.Values.All(Protocol.IsSha))
            throw new InvalidDataException("成品映射需要 Bukkit 及可选的客户端编号，值为小写 SHA-256");
        var reports = summaries.Select(MatrixCheckpoint.FromSummary).ToArray();
        if (reports.Select(r => (r.PlanHash, r.Release)).Distinct().Count() != 1 ||
            reports.Select(r => r.Batch).Distinct().Count() != reports.Length)
            throw new InvalidDataException("历史批次重复或兼容计划、发行版本不一致");

        var history = reports.SelectMany(report => report.Items.Zip(report.Rows,
            (item, row) => (report.Batch, report.Started, item, row))).ToLookup(x => x.item.Id);
        var decisions = new Dictionary<string, K16Decision>();
        var remaining = new Dictionary<string, string>();
        var clients = new Dictionary<string, string>();
        using var queue = JsonDocument.Parse(File.ReadAllBytes(source), new() { AllowDuplicateProperties = false });
        foreach (var entry in queue.RootElement.EnumerateArray())
        {
            string Get(string name) => entry.GetProperty(name).GetString() ?? throw new InvalidDataException(name);
            string server = Get("id"), client = Get("client"), id = $"{server}.K16.{client}";
            string hash = pins.GetValueOrDefault(client, Get("sha256"));
            if (!Regex.IsMatch(server, @"\A[LP][0-9]+\z") || !Regex.IsMatch(client, @"\AV[0-9]+\z") ||
                !Protocol.IsSha(hash) || clients.TryGetValue(client, out var old) && old != hash ||
                !entry.GetProperty("cases").EnumerateArray().Select(c => c.GetString()).SequenceEqual(["N05", "R01"]))
                throw new InvalidDataException($"{id} 旧队列的范围或成品无效");
            clients[client] = hash;
            var matches = history[id].Where(x =>
                x.item is { Kind: "plugin", Case: "K16", Layer: "L4", Blocker: null } &&
                x.item.PlanId == server && x.item.Client == client && x.item.Server == Get("server") &&
                x.item.Build == Get("build") && x.item.Minecraft == Get("mc") &&
                x.item.ClientLoader == Get("loader") && x.item.ClientBuild == Get("version") &&
                x.item.Checks.SequenceEqual(["K16", "N01", "N02", "N03", "N04", "N05", "R01"]) &&
                x.item.JarHashes.SequenceEqual([serverHash, hash]))
                .OrderByDescending(x => x.row.Started ?? x.Started).ToArray();
            // Never fall back to an older success after a later failed or unverifiable attempt.
            var latest = matches.FirstOrDefault();
            var row = latest.row;
            string status = row == null ? history.Contains(id) ? "TARGET_CHANGED" : "NOT_RUN"
                : row.Unstable ? "UNSTABLE" : row.Status;
            if (!decisions.TryAdd(id, new(id, status, latest.Batch, row?.EvidenceHash, hash)))
                throw new InvalidDataException($"{id} 旧队列重复");
            if (row == null || !MatrixCheckpoint.Stable(row))
            {
                remaining[server] = serverHash;
                remaining[client] = hash;
            }
        }
        if (decisions.Count is 0 or > 4096 || pins.Keys.Any(key => key != "Bukkit" && !clients.ContainsKey(key)))
            throw new InvalidDataException("K16 队列大小或成品编号无效");
        var ids = decisions.Values.Where(d => d.Status != "PASS").Select(d => d.Id).ToArray();
        return new(ids.Length == 0 ? null : new(2, "remaining", ids, remaining), decisions.Values.ToArray());
    }
}
