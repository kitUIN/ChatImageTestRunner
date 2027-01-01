using System.Text.Json;
using Runner.Minecraft;
using Runner.Services.Compatibility;

namespace Runner.Tests;

public sealed class CompatBatchTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("Runner-matrix-");
    private static readonly CompatCapacity Idle = new(16, 5, 24000, 44000);

    public void Dispose() => root.Delete(true);

    private static CompatItem Row(string id, string? error = null) =>
        new(id, "native", "1.19", "Forge", "41.1.0", "仅 ChatImage", "K01", "V35", "复启", error, "hash", null);

    private static CompatPlan Plan(params CompatItem[] items) => new("plan", "manifest", "inventory", items);

    private Task<CompatSummary> Run(CompatPlan plan, Func<CompatItem, Action<string>, CancellationToken, Task<string>> execute,
        string? resume = null, bool retry = false, Func<CompatCapacity>? resources = null,
        CancellationToken ct = default, int seconds = 5) =>
        CompatBatch.ScheduleAsync(root.FullName, plan, 2, TimeSpan.FromSeconds(seconds), resume, retry,
            resources ?? (() => Idle), execute, TimeSpan.FromMilliseconds(10), ct);

    private Task<string> Save(CompatItem row, string state = "PASS")
    {
        string path = Path.Combine(root.FullName, row.Id + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, JsonSerializer.Serialize(new { status = state }));
        return Task.FromResult(path);
    }

    [Fact]
    public void CapacityReservesMemoryDiskAndCpuAndAllowsAZeroLimit()
    {
        Assert.Equal(4, Idle.Limit(8));
        Assert.Equal(1, Idle.Limit(1));
        Assert.Equal(0, (Idle with { CpuPercent = 85 }).Limit(8));
        Assert.Equal(0, (Idle with { DiskMb = 5119 }).Limit(8));
        Assert.Equal(0, (Idle with { FreeMb = 6655 }).Limit(8));
        Assert.Equal(1, (Idle with { FreeMb = 6656 }).Limit(8));
        Assert.Equal(1, (Idle with { Processors = 2 }).Limit(8));
    }

    [Fact]
    public async Task BackPressurePausesNewStartsAndKeepsRunningJobsAlive()
    {
        var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int tick = 0, active = 0;
        var summary = await Run(Plan(Row("V01"), Row("V02"), Row("V03")), async (item, _, token) =>
        {
            Assert.InRange(Interlocked.Increment(ref active), 1, 2);
            if (item.Id != "V01") Assert.True(Volatile.Read(ref tick) >= 4);
            if (item.Id == "V02") unblock.TrySetResult();
            await unblock.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
            Interlocked.Decrement(ref active);
            return await Save(item);
        }, resources: () => Interlocked.Increment(ref tick) is 2 or 3 ? Idle with { CpuPercent = 98 } : Idle);
        Assert.Equal("PASS", summary.Status);
        Assert.Equal(2, summary.PeakParallel);
        var log = File.ReadAllText(Path.Combine(Path.GetDirectoryName(summary.ReportPath)!, "load.jsonl"));
        Assert.Contains("\"limit\":0,\"active\":1", log);
    }

    [Fact]
    public async Task SeparateBlockedAndPartialAndNeverEraseEarlierFailures()
    {
        var plan = Plan(Row("V01"), Row("V02"), Row("V03"), Row("V04", "无驱动"));
        var first = await Run(plan, (item, _, _) => item.Id switch
        {
            "V01" => throw new InvalidOperationException("版本错误"),
            "V02" => Save(item, "PARTIAL"),
            "V03" => Save(item),
            _ => throw new Exception()
        });
        Assert.Equal((1, 1, 1, 1), (first.Passed, first.Failed, first.Partial, first.Blocked));
        Assert.Contains("版本错误", File.ReadAllText(first.ReportPath));
        string events = Path.Combine(Path.GetDirectoryName(first.ReportPath)!, "results.jsonl");
        string original = File.ReadAllText(events);
        var resumed = await Run(plan, (_, _, _) => throw new Exception(), first.Batch);
        Assert.Equal(first, resumed);
        Assert.Equal(original, File.ReadAllText(events));
        var retried = await Run(plan, (row, _, _) => Save(row), first.Batch, true);
        Assert.Equal((3, 1, 1), (retried.Passed, retried.Blocked, retried.Unstable));
        Assert.Equal("FAIL", retried.Status);
        Assert.StartsWith(original, File.ReadAllText(events));
        Assert.Equal(1, File.ReadLines(events).Count(x => x.Contains("V03") && x.Contains("RUNNING")));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            Run(plan with { InventoryHash = "changed" }, (row, _, _) => Save(row), first.Batch));
        File.AppendAllText(root.EnumerateFiles("V03*.json").Single().FullName, "changed");
        await Assert.ThrowsAsync<InvalidDataException>(() => Run(plan, (row, _, _) => Save(row), first.Batch));
    }

    [Fact]
    public async Task CancelAndResumeKeepPendingRowsAndTrimOnlyATornAppend()
    {
        using var stop = new CancellationTokenSource();
        var plan = Plan(Row("V01"), Row("V02"));
        var first = await Run(plan, async (_, _, ct) =>
        {
            stop.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            throw new Exception();
        }, ct: stop.Token, resources: () => Idle with { FreeMb = 6656 });
        Assert.Equal((1, 1), (first.Cancelled, first.NotRun));
        var path = Path.Combine(Path.GetDirectoryName(first.ReportPath)!, "results.jsonl");
        string before = File.ReadAllText(path);
        File.AppendAllText(path, "{\"id\":");
        var result = await Run(plan, (item, _, _) => Save(item), first.Batch);
        Assert.Equal(2, result.Passed);
        Assert.StartsWith(before, File.ReadAllText(path));
        Assert.Equal(6, File.ReadLines(path).Count());
    }

    [Fact]
    public async Task WindowClosesWithoutForcingAnUnsafeFirstJob()
    {
        var result = await Run(Plan(Row("V01")), (_, _, _) => throw new Exception(),
            resources: () => Idle with { FreeMb = 0 }, seconds: 1);
        Assert.Equal("INCOMPLETE", result.Status);
        Assert.Equal(1, result.NotRun);
        Assert.Equal(0, result.PeakParallel);
    }

    [Fact]
    public void CsvPreflightRejectsAmbiguousSelectionsAndNeverRunsUnconfiguredEnvironments()
    {
        var csv = Path.Combine(root.FullName, "matrix.csv");
        var manifest = Path.Combine(root.FullName, "builds.json");
        var inventory = Path.Combine(root.FullName, "inventory.json");
        root.CreateSubdirectory("2.0.0");
        File.WriteAllText(manifest, """{"protocol":2,"version":"2.0.0","code_version":"2.0.0","targets":{"x":{}}}""");
        File.WriteAllText(inventory, "{}");
        const string header = "plan_id,kind,runtime_mc,server,build,screening,server_target,conditions,cases,client_refs\n";
        const string row = "V09,native,1.20.1,Fabric,0.20.1,候选,Styled Chat 2.2.4,,K14,V09\n";
        File.WriteAllText(csv, header + row + "P11,plugin,1.20.1,Paper,#196,阻塞,Bukkit,\"one,two\",K15,V09\n");
        CompatPlan Read(string? selection) => CompatPlan.Load(csv, manifest, inventory, selection, default);
        var plan = Read(null);
        Assert.Equal(2, plan.Blocked);
        Assert.Contains("one,two", plan.Items[1].Blocker);
        Assert.Equal("V09", Assert.Single(Read("v09").Items).Id);
        Assert.Throws<ArgumentException>(() => Read("V09,V99"));
        File.AppendAllText(csv, row);
        Assert.Throws<InvalidDataException>(() => Read(null));
        Assert.False(Directory.Exists(Path.Combine(root.FullName, "instances")));
    }

    [Fact]
    public void PluginAuditRequiresActualRegistrationAndCleanup()
    {
        var probe = new LocalServerProbe("bukkit", "1.20.1", "#196", "", "", "", "",
            Bukkit: new("Paper", "2.0.0", "", ""));
        string id = Guid.NewGuid().ToString();
        void Write(string phase, bool enabled, int receivers)
        {
            var folder = root.CreateSubdirectory("plugins/CIChannelAudit");
            var lines = new[]
            {
                $"phase={phase}", "server=Paper", "present=true",
                "pluginClass=io.github.kituin.chatimage.bukkit.ChatImagePlugin", "pluginSource=ChatImage-release.jar",
                "pluginVersion=2.0.0", $"world={id}", "marker=73", $"receivers={receivers}",
                $"enabled={enabled.ToString().ToLowerInvariant()}", $"sender={enabled.ToString().ToLowerInvariant()}",
                enabled ? "incoming=[chatimage\\:v2_c2s]" : "incoming=[]",
                enabled ? "outgoing=[chatimage\\:v2_s2c]" : "outgoing=[]",
                enabled ? "owned=1" : "owned=0", enabled ? "senders=1" : "senders=0"
            };
            File.WriteAllLines(Path.Combine(folder.FullName, phase + ".properties"), lines);
        }
        Write("ready", true, 1);
        Write("disabled", false, 0);
        Assert.Equal(id, probe.VerifyChannels(root.FullName, 1, 73));
        Write("ready", true, 1);
        Write("disabled", false, 1);
        Assert.Throws<InvalidDataException>(() => probe.VerifyChannels(root.FullName, 2, 73));
    }
}
