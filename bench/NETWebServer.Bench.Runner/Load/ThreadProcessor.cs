using System.Runtime.InteropServices;

namespace NETWebServer.Bench.Runner.Load;

/// <summary>Keeps the current thread on one processor.</summary>
internal static class ThreadProcessor
{
    /// <summary>Does nothing where the system does not allow it. Results are then only noisier.</summary>
    public static void Choose(int processor)
    {
        if (OperatingSystem.IsWindows())
        {
            if (processor < nint.Size * 8)
            {
                _ = SetThreadAffinityMask(GetCurrentThread(), (nint)1 << processor);
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            var mask = new byte[128];
            if (processor < mask.Length * 8)
            {
                mask[processor / 8] = (byte)(1 << (processor % 8));

                // 0 is the current thread.
                _ = SetAffinity(0, mask.Length, mask);
            }
        }
    }

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetCurrentThread();

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint SetThreadAffinityMask(nint thread, nint mask);

    [DllImport("libc", EntryPoint = "sched_setaffinity")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories)]
    private static extern int SetAffinity(int process, nint size, byte[] mask);
}
