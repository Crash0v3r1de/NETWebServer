using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace NETWebServer.Bench.Runner;

/// <summary>How busy the load machine was. Shares are from 0 to 1; the link share is null when it does not apply.</summary>
internal sealed record MachineUse(double Cpu, double? Link);

/// <summary>Watches this machine's processors and network link during one step.</summary>
internal sealed class MachineLoad
{
    /// <summary>Above this, the load machine or the network may be the limit, not the engine.</summary>
    public const double Limit = 0.70;

    private readonly NetworkInterface? _link;
    private readonly double _linkBits;
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly (double Busy, double Total) _cpu = ReadCpu();
    private readonly (long Received, long Sent) _bytes;

    /// <param name="local">This machine's address on the test network, or null on one machine.</param>
    /// <param name="linkBits">The measured speed of the link in bits per second.</param>
    public MachineLoad(IPAddress? local, double linkBits)
    {
        _link = local is null || linkBits <= 0 ? null : MachineInfo.InterfaceOf(local);
        _linkBits = linkBits;
        _bytes = ReadBytes();
    }

    public MachineUse Stop()
    {
        double seconds = Stopwatch.GetElapsedTime(_started).TotalSeconds;
        (double busy, double total) = ReadCpu();
        (long received, long sent) = ReadBytes();
        double cpu = total > _cpu.Total ? (busy - _cpu.Busy) / (total - _cpu.Total) : 0;
        long most = Math.Max(received - _bytes.Received, sent - _bytes.Sent);
        return new MachineUse(cpu, _link is null ? null : most * 8 / seconds / _linkBits);
    }

    private (long Received, long Sent) ReadBytes()
    {
        IPInterfaceStatistics? statistics = _link?.GetIPStatistics();
        return statistics is null ? (0, 0) : (statistics.BytesReceived, statistics.BytesSent);
    }

    private static (double Busy, double Total) ReadCpu()
    {
        if (OperatingSystem.IsWindows())
        {
            // The kernel time includes the idle time.
            return GetSystemTimes(out long idle, out long kernel, out long user) ? (kernel + user - idle, kernel + user) : (0, 0);
        }

        // cpu user nice system idle iowait irq softirq steal
        double[] times = [.. File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Take(8)
            .Select(t => double.Parse(t, CultureInfo.InvariantCulture))];
        return (times.Sum() - times[3] - times[4], times.Sum());
    }

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
}
