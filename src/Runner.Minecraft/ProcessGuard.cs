using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Runner.Minecraft;

/// <summary>
/// Own a single launched process and its descendants until their normal shutdown.
/// Windows closes the last non-inheritable job handle even if the runner crashes.
/// </summary>
public static class ProcessGuard
{
    private const uint KillOnJobClose = 0x2000;
    private const int ExtendedLimitInformation = 9;

    // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, including BASIC_LIMIT_INFORMATION and IO_COUNTERS.
    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long ProcessTime, JobTime;
        public uint LimitFlags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperations, WriteOperations, OtherOperations;
        public ulong ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, nint name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref JobLimits limits, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    internal static Process Start(ProcessStartInfo start, out IDisposable lifetime)
    {
        var process = Process.Start(start) ?? throw new IOException("无法启动 Java 进程");
        try
        {
            lifetime = Attach(process);
            return process;
        }
        catch
        {
            using (process)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) when (process.HasExited) { }
                process.WaitForExit();
            }
            throw;
        }
    }

    /// <summary>Call immediately after Start, inside the caller's process cleanup scope.</summary>
    public static IDisposable Attach(Process process)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("进程保护需要 Windows");
        var job = CreateJobObjectW(0, 0);
        try
        {
            var limits = new JobLimits { LimitFlags = KillOnJobClose };
            if (job.IsInvalid || !SetInformationJobObject(job, ExtendedLimitInformation, ref limits, Marshal.SizeOf<JobLimits>()) ||
                !AssignProcessToJobObject(job, process.SafeHandle))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法为测试进程启用退出保护");
            return job;
        }
        catch
        {
            job.Dispose();
            throw;
        }
    }
}
