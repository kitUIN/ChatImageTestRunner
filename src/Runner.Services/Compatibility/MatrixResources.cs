using System.Diagnostics;
using Microsoft.Win32;

namespace Runner.Services.Compatibility;

public sealed record MatrixBudget(int ReserveMemory = 4096, int ReserveDisk = 4096,
    int ReserveVram = 1024, int CpuLimit = 85, int GpuLimit = 80, int Graphics = 1, string Strategy = "balanced")
{
    public void Validate()
    {
        if (ReserveMemory < 0 || ReserveDisk < 0 || ReserveVram < 0 || CpuLimit is < 1 or > 100 ||
            GpuLimit is < 1 or > 100 || Graphics is < 0 or > 8 || Strategy is not ("balanced" or "fifo" or "pipeline"))
            throw new ArgumentException("资源保留量、图形槽、负载阈值或策略无效");
    }

    internal string? Limit(MatrixItem item, CompatCapacity sample, int jobs, int max, int graphics, long ram, long disk)
    {
        if (sample.CpuPercent >= CpuLimit || jobs >= Math.Min(max, Math.Max(1, sample.Processors*(CpuLimit-sample.CpuPercent)/300)))
            return "CPU 或并发上限";
        if (ram < MatrixRuntime.Memory(item)) return "可用内存不足";
        if (disk < Disk(item)) return "可用磁盘不足";
        if (item.Layer != "L3")
        {
            if (graphics >= Graphics || graphics > 0 && sample.Gpu?.FreeMb == null) return "图形槽已占用或缺少显存采样";
            if (sample.Gpu?.Busy >= GpuLimit) return "GPU 负载过高";
            if (sample.Gpu?.FreeMb is { } free && free - ReserveVram < (item.Layer == "L4" ? 2048 : 1024))
                return "显存不足";
        }
        return null;
    }

    internal static int Disk(MatrixItem i) => i.Case switch
    {
        "K17" when i.PlanId=="L25" => 12288,
        "K17" or "K03" or "K04" => 7168,
        "K14" => 3072,
        "K08" or "K10" or "K11" => 4096,
        _ => i.Layer switch { "L4" => 4096, "L2" => 2048, _ => 1024 }
    };
}

public sealed record GpuSample(string Model, int? Busy, long? TotalMb, long? FreeMb)
{
    private static readonly Lazy<GpuSample?> Fallback = new(Discover);
    private static GpuSample? Discover()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (key == null) return null;
            foreach (var name in key.GetSubKeyNames().Where(n => n.All(char.IsDigit)))
            {
                using var adapter = key.OpenSubKey(name);
                if (adapter?.GetValue("HardwareInformation.qwMemorySize") is long bytes && bytes > 0)
                    return new(adapter.GetValue("DriverDesc") as string ?? "GPU", null, bytes >> 20, null);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return null;
    }

    internal static GpuSample? Read()
    {
        var exe = Path.Combine(Environment.SystemDirectory,"nvidia-smi.exe");
        if (!File.Exists(exe)) return Fallback.Value;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(exe) {
                UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true,
                ArgumentList = { "--query-gpu=name,utilization.gpu,memory.total,memory.free", "--format=csv,noheader,nounits" }
            })!;
            if (!process.WaitForExit(1200)) process.Kill();
            else if (process.ExitCode == 0 && process.StandardOutput.ReadLine()?.Split(',', StringSplitOptions.TrimEntries)
                is [var model,var load,var total,var free] && int.TryParse(load,out int percent) &&
                long.TryParse(total,out long size) && long.TryParse(free,out long available))
                return new(model,percent,size,available);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        return Fallback.Value;
    }
}

internal sealed record NodeHealth(bool Graphics, bool Eula, bool AllowServer, bool AllowNetwork,
    int MemoryBudget, int[] Java, string[] Drivers, string[] Cached, Dictionary<string,string> Unavailable,
    string[] Installed, string[] LaunchVerified);
