using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Net;
using NETWebServer.Store;
using NETWebServer.StreamProxy;

namespace NETWebServer.Server;

/// <summary>The numbers that belong to no request: connections, memory, limits, logs and reloads.</summary>
internal sealed class ProcessMetrics(ConnectionTable connections, HttpServices services, ServerLogs logs)
{
    private readonly long _started = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private long _reloads;
    private long _failedReloads;
    private volatile bool _lastFailed;
    private volatile HttpConfig? _http;
    private volatile StreamConfig? _stream;

    /// <summary>Outlives every configuration.</summary>
    public StreamMetrics Sessions { get; } = new();

    public void Applied(HttpConfig? http, StreamConfig? stream)
    {
        _http = http;
        _stream = stream;
    }

    public void Reloaded(bool succeeded)
    {
        _lastFailed = !succeeded;
        Interlocked.Increment(ref succeeded ? ref _reloads : ref _failedReloads);
    }

    public void Write(MetricsText text)
    {
        text.Begin("build_info", "gauge", "Always 1. The label is the version.");
        text.Add(1, ("version", Program.Version));
        text.Single("start_time_seconds", "gauge", "When the server started, in seconds since 1970.", _started);

        text.Single("connections", "gauge", "Open client connections.", connections.Count);
        text.Single("accepted_connections_total", "counter", "Client connections accepted.", connections.Accepted);
        text.Begin("refused_connections_total", "counter", "Client connections closed at once, by reason.");
        text.Add(connections.RefusedFor(Refusal.TotalLimit), ("reason", "worker_connections"));
        text.Add(connections.RefusedFor(Refusal.ClientLimit), ("reason", "connections_per_client"));
        text.Add(connections.RefusedFor(Refusal.Memory), ("reason", "memory_budget"));

        text.Single("memory_budget_bytes", "gauge", "The configured memory budget.", services.Budget.Limit);
        text.Begin("memory_budget_used_bytes", "gauge", "Memory charged to the budget, by use.");
        foreach (MemoryUse use in Enum.GetValues<MemoryUse>())
        {
            text.Add(services.Budget.UsedBy(use), ("use", use.ToString().ToLowerInvariant()));
        }

        text.Single("rented_buffers", "gauge", "Buffers that requests are using.", services.Buffers.Rented);
        text.Single("process_memory_bytes", "gauge", "Physical memory of the process.", Environment.WorkingSet);
        text.Single("process_cpu_seconds_total", "counter", "Processor time used.", Environment.CpuUsage.TotalTime.TotalSeconds);
        text.Single("managed_heap_bytes", "gauge", "Memory of .NET objects.", GC.GetTotalMemory(false));
        text.Begin("garbage_collections_total", "counter", "Garbage collections by generation.");
        for (int generation = 0; generation <= GC.MaxGeneration; generation++)
        {
            text.Add(GC.CollectionCount(generation), ("generation", generation.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        text.Single("garbage_collection_pause_seconds_total", "counter", "Time that all requests waited for the garbage collector.", GC.GetTotalPauseDuration().TotalSeconds);

        IReadOnlyList<(ZoneId Id, LimitZone Zone)> zones = services.Zones.All;
        text.Begin("limit_zone_entries", "gauge", "Clients or other keys in a zone.");
        WriteZones(text, zones, z => z.Count);
        text.Begin("limit_zone_capacity", "gauge", "Keys that a zone has room for.");
        WriteZones(text, zones, z => z.Capacity);

        text.Single("log_entries_dropped_total", "counter", "Log entries that were lost.", logs.Dropped);
        text.Begin("reloads_total", "counter", "Reloads by result.");
        text.Add(Interlocked.Read(ref _reloads), ("result", "ok"));
        text.Add(Interlocked.Read(ref _failedReloads), ("result", "failed"));
        text.Single("last_reload_failed", "gauge", "1 if the configuration files could not be used at the last reload.", _lastFailed ? 1 : 0);

        text.Begin("certificate_expires_seconds", "gauge", "When a certificate ends, in seconds since 1970.");
        foreach (IGrouping<string, DateTime> certificate in (_http?.Certificates ?? []).Concat(_stream?.Certificates ?? []).GroupBy(c => c.Subject, c => c.NotAfter))
        {
            text.Add(new DateTimeOffset(certificate.Min()).ToUnixTimeSeconds(), ("subject", certificate.Key));
        }

        _http?.WriteMetrics(text);
        if (_stream is { } stream)
        {
            Sessions.Write(text);
            stream.WriteMetrics(text);
        }
    }

    private static void WriteZones(MetricsText text, IReadOnlyList<(ZoneId Id, LimitZone Zone)> zones, Func<LimitZone, double> value)
    {
        // While a reload replaces a zone, there may be two with the same name.
        foreach (var zone in zones.GroupBy(z => (z.Id.Name, z.Id.Kind), z => value(z.Zone)))
        {
            text.Add(zone.Sum(), ("zone", zone.Key.Name), ("kind", zone.Key.Kind.ToString().ToLowerInvariant()));
        }
    }
}
