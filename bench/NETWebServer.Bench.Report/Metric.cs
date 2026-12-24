namespace NETWebServer.Bench.Report;

/// <summary>A measured value: its name in the result files, how to show it, and which direction is good.</summary>
public sealed record Metric(string Name, string Title, string Unit, bool HigherIsBetter = false)
{
    public static readonly Metric Capacity = new("capacity", "Highest rate with p99 under 10 ms", "req/s", true);
    public static readonly Metric CapacityPerCore = new("capacity_per_core", "Highest rate per core, p99 under 10 ms", "req/s", true);
    public static readonly Metric Requests = new("requests_per_second", "Requests per second", "req/s", true);
    public static readonly Metric Bandwidth = new("bytes_per_second", "Body bytes per second", "bytes", true);
    public static readonly Metric P50 = new("latency_p50_ms", "Latency p50", "ms");
    public static readonly Metric P90 = new("latency_p90_ms", "Latency p90", "ms");
    public static readonly Metric P99 = new("latency_p99_ms", "Latency p99", "ms");
    public static readonly Metric P999 = new("latency_p999_ms", "Latency p99.9", "ms");
    public static readonly Metric Max = new("latency_max_ms", "Latency maximum", "ms");
    public static readonly Metric FirstByte = new("first_byte_p99_ms", "Time to first byte p99", "ms");
    public static readonly Metric Connect = new("connect_mean_ms", "New connection time, mean", "ms");
    public static readonly Metric Cpu = new("cpu_us_per_request", "CPU per request", "us");
    public static readonly Metric CpuUser = new("cpu_user_us_per_request", "CPU per request, user", "us");
    public static readonly Metric CpuKernel = new("cpu_kernel_us_per_request", "CPU per request, kernel", "us");
    public static readonly Metric CpuShare = new("cpu_cores_used", "CPU cores used", "cores");
    public static readonly Metric Allocated = new("allocated_bytes_per_request", "Allocated per request", "bytes");
    public static readonly Metric GcCount = new("gc_count", "Garbage collections", "");
    public static readonly Metric GcPause = new("gc_pause_ms_per_second", "GC pause per second", "ms");
    public static readonly Metric IdleProcess = new("private_idle_bytes", "Memory of an idle process", "bytes");
    public static readonly Metric IdleConnection = new("private_bytes_per_idle_connection", "Memory per idle connection", "bytes");
    public static readonly Metric IdleConnectionManaged = new("managed_bytes_per_idle_connection", "Managed memory per idle connection", "bytes");
    public static readonly Metric ActiveConnection = new("private_bytes_per_active_connection", "Memory per active connection", "bytes");
    public static readonly Metric PeakPrivate = new("private_peak_bytes", "Peak memory", "bytes");
    public static readonly Metric PeakWorkingSet = new("working_set_peak_bytes", "Peak working set", "bytes");
    public static readonly Metric LeftOver = new("private_after_bytes", "Memory left after load", "bytes");
    public static readonly Metric Growth = new("memory_growth_bytes_per_hour", "Memory growth per hour", "bytes");
    public static readonly Metric Threads = new("threads_peak", "Threads, peak", "");
    public static readonly Metric Handles = new("handles_peak", "Handles or files, peak", "");
    public static readonly Metric Errors = new("errors", "Failed requests", "");
    public static readonly Metric Recovery = new("recovery_ms", "Recovery after overload", "ms");
    public static readonly Metric Startup = new("startup_ms", "Startup time", "ms");
    public static readonly Metric ProgramSize = new("program_bytes", "Program size", "bytes");

    /// <summary>In the order the report shows them. Metrics that are not listed appear only in the data files.</summary>
    public static IReadOnlyList<Metric> All { get; } =
    [
        Capacity, CapacityPerCore, Requests, Bandwidth, P50, P90, P99, P999, Max, FirstByte, Connect, Recovery, Errors,
        Cpu, CpuUser, CpuKernel, CpuShare, Allocated, GcCount, GcPause,
        IdleProcess, IdleConnection, IdleConnectionManaged, ActiveConnection, PeakPrivate, PeakWorkingSet, LeftOver, Growth,
        Threads, Handles, Startup, ProgramSize,
    ];

    public static Metric? Find(string name) => All.FirstOrDefault(m => m.Name == name);
}
