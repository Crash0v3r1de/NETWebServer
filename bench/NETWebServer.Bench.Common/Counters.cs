using System.Diagnostics;
using System.Runtime;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NETWebServer.Bench.Common;

/// <summary>One reading of a subject's use of the machine. Totals count from the start of the process.</summary>
public sealed record Counters
{
    public long UptimeMs { get; init; }

    public long AllocatedBytes { get; init; }

    public int Gen0 { get; init; }

    public int Gen1 { get; init; }

    public int Gen2 { get; init; }

    public double GcPauseMs { get; init; }

    public long ManagedHeapBytes { get; init; }

    public long WorkingSetBytes { get; init; }

    /// <summary>Memory only this process uses. On Linux: anonymous memory in RAM or swap.</summary>
    public long PrivateBytes { get; init; }

    public double UserMs { get; init; }

    public double KernelMs { get; init; }

    public int Threads { get; init; }

    public int Handles { get; init; }

    public long Connections { get; init; }

    public bool ServerGc { get; init; }

    public int Processors { get; init; }

    public string ToJson() => JsonSerializer.Serialize(this, CountersJson.Default.Counters);

    public static Counters Parse(string json) =>
        JsonSerializer.Deserialize(json, CountersJson.Default.Counters) ?? throw new JsonException("no counters");

    /// <summary>Reads the current process.</summary>
    internal static Counters Read(long connections)
    {
        using Process process = Process.GetCurrentProcess();
        return ReadProcess(process) with
        {
            AllocatedBytes = GC.GetTotalAllocatedBytes(),
            Gen0 = GC.CollectionCount(0),
            Gen1 = GC.CollectionCount(1),
            Gen2 = GC.CollectionCount(2),
            GcPauseMs = GC.GetTotalPauseDuration().TotalMilliseconds,
            ManagedHeapBytes = GC.GetTotalMemory(forceFullCollection: false),
            Connections = connections,
            ServerGc = GCSettings.IsServerGC,
            Processors = Environment.ProcessorCount,
        };
    }

    /// <summary>What the system knows about any process. Used for nginx, which has no counters of its own.</summary>
    public static Counters ReadProcess(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        (double user, double kernel) = CpuTime.Read(process);
        return new Counters
        {
            UptimeMs = (long)(DateTime.Now - process.StartTime).TotalMilliseconds,
            WorkingSetBytes = process.WorkingSet64,
            PrivateBytes = OperatingSystem.IsLinux() ? LinuxAnonymousMemory(process.Id) : process.PrivateMemorySize64,
            UserMs = user,
            KernelMs = kernel,
            Threads = process.Threads.Count,
            Handles = process.HandleCount,
        };
    }

    private static long LinuxAnonymousMemory(int processId)
    {
        long kilobytes = 0;
        foreach (string line in File.ReadLines($"/proc/{processId}/status"))
        {
            if (line.StartsWith("RssAnon:", StringComparison.Ordinal) || line.StartsWith("VmSwap:", StringComparison.Ordinal))
            {
                kilobytes += long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[^2]);
            }
        }

        return kilobytes * 1024;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Counters))]
internal sealed partial class CountersJson : JsonSerializerContext;
