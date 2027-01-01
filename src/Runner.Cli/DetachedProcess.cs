using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

internal static class DetachedProcess
{
    public static Process StartCli(params string[] args)
    {
        string exe = Environment.ProcessPath!;
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Runner.Cli.dll"));
        foreach (var arg in args) info.ArgumentList.Add(arg);
        return Start(info);
    }

    // Process.Start can inherit unrelated inheritable handles on Windows even
    // with all three streams redirected. In particular, PowerShell can be left
    // waiting for EOF on its capture pipe for the lifetime of the supervisor.
    [StructLayout(LayoutKind.Sequential)]
    private struct Startup
    {
        internal uint Size;
        internal nint Reserved, Desktop, Title;
        internal uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
        internal ushort Show, ReservedSize;
        internal nint ReservedBuffer, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Child
    {
        internal nint Process, Thread;
        internal int Id, ThreadId;
    }

    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, nint processSecurity,
        nint threadSecurity, bool inherit, uint flags, nint environment, string directory,
        ref Startup startup, out Child child);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    private static string Quote(string value)
    {
        if (value.Contains('"') || value.Contains('\0')) throw new ArgumentException("无效的进程参数");
        int trailing = value.Length - value.TrimEnd('\\').Length;
        return "\"" + value + new string('\\',trailing) + "\"";
    }

    public static Process Start(ProcessStartInfo info)
    {
        if (!OperatingSystem.IsWindows()) return Process.Start(info) ?? throw new IOException("控制器启动失败");
        var line = new StringBuilder(Quote(info.FileName));
        foreach (var arg in info.ArgumentList) line.Append(' ').Append(Quote(arg));
        var startup = new Startup { Size=(uint)Marshal.SizeOf<Startup>() };
        const uint createNoWindow = 0x08000000;
        if (!CreateProcessW(info.FileName,line,0,0,false,createNoWindow,0,Environment.CurrentDirectory,ref startup,out var child))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try { return Process.GetProcessById(child.Id); }
        finally { CloseHandle(child.Thread); CloseHandle(child.Process); }
    }
}
