using System.Runtime.InteropServices;
using Runner.Worker;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Runner.Tests")]

namespace Runner.Services.Compatibility;

public sealed record CompatCapacity(int Processors, double CpuPercent, long FreeMb, long DiskMb, GpuSample? Gpu = null)
{
    // Budget includes JVM native memory and the copied installation. Count all new starts
    // against a single snapshot, even before their JVMs have allocated any heap.
    public int Limit(int maximum)
    {
        int cpu = CpuPercent >= 85 ? 0 : Math.Max(1, (int)(Processors * (85 - CpuPercent) / 300));
        long ram = Math.Max(0, FreeMb - 4096) / 2560;
        long disk = Math.Max(0, DiskMb - 4096) / 1024;
        return (int)Math.Min(Math.Min(maximum, cpu), Math.Min(ram, disk));
    }
}

internal sealed class CompatSampler
{
    private readonly BootExecutor executor;
    private (ulong Idle, ulong Total) previous;

    public CompatSampler(string dataDir)
    {
        executor = new BootExecutor(dataDir);
        previous = Times();
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);

    private static (ulong, ulong) Times()
    {
        if (!OperatingSystem.IsWindows() || !GetSystemTimes(out var idle, out var kernel, out var user))
            throw new InvalidOperationException("无法采样 Windows CPU 空闲时间");
        return (idle, kernel + user);
    }

    public CompatCapacity Read()
    {
        var (idle, total) = Times();
        var elapsed = total - previous.Total;
        double busy = elapsed == 0 ? 100 : 100 - 100d * (idle - previous.Idle) / elapsed;
        previous = (idle, total);
        var host = executor.Inspect(true, int.MaxValue);
        return new(Environment.ProcessorCount, Math.Round(Math.Clamp(busy, 0, 100), 1), host.FreeMb, host.DiskMb, GpuSample.Read());
    }
}
