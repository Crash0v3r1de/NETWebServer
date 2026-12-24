using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NETWebServer.Bench.Common;

/// <summary>
/// Processor time of a process. Windows adds to the usual user and kernel times only at each clock
/// tick, which is far too coarse for a server that works in very short bursts. Its cycle counter is
/// exact, so the total comes from there and the ticks only decide how it is split.
/// </summary>
internal static class CpuTime
{
    private static readonly Lazy<double> CyclesPerMs = new(MeasureCyclesPerMs);

    public static (double UserMs, double KernelMs) Read(Process process)
    {
        double user = process.UserProcessorTime.TotalMilliseconds;
        double kernel = process.PrivilegedProcessorTime.TotalMilliseconds;
        if (!OperatingSystem.IsWindows() || !QueryProcessCycleTime(process.SafeHandle, out ulong cycles))
        {
            return (user, kernel);
        }

        double total = cycles / CyclesPerMs.Value;
        double share = user + kernel > 0 ? user / (user + kernel) : 0.5;
        return (total * share, total * (1 - share));
    }

    /// <summary>Works on one thread for a moment and compares its cycles with the clock.</summary>
    private static double MeasureCyclesPerMs()
    {
        // The best of several tries is the one that was interrupted least.
        double best = 0;
        for (int i = 0; i < 5; i++)
        {
            QueryThreadCycleTime(GetCurrentThread(), out ulong before);
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 5)
            {
                // Busy on purpose.
            }

            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            QueryThreadCycleTime(GetCurrentThread(), out ulong after);
            best = Math.Max(best, (after - before) / elapsed);
        }

        return best;
    }

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryProcessCycleTime(SafeHandle process, out ulong cycles);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryThreadCycleTime(nint thread, out ulong cycles);

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetCurrentThread();
}
