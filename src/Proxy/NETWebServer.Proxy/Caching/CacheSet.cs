using NETWebServer.Cache;
using NETWebServer.Http;

namespace NETWebServer.Proxy;

/// <summary>A cache that a configuration names. The cache itself outlives the configuration if the next one has it too.</summary>
internal sealed class ZoneUse(ZoneOptions options)
{
    private CacheZone? _zone;
    private HttpServices? _services;

    public ZoneOptions Options { get; } = options;

    public CacheZone Zone => _zone ?? throw new InvalidOperationException("The configuration is not active.");

    // Windows does not tell upper from lower case in paths, so neither may we: two zones would fight over one folder.
    private string Name => "cache:" + (OperatingSystem.IsWindows() ? Options.Folder.ToUpperInvariant() : Options.Folder);

    public void Activate(HttpServices services)
    {
        try
        {
            CacheZone zone = services.Shared.Acquire(Name, () => CacheZone.Open(Options, services.Budget, services.Log));
            try
            {
                zone.Use(Options);
            }
            catch (IOException)
            {
                services.Shared.Release(Name);
                throw;
            }

            _zone = zone;
            _services = services;
        }
        catch (IOException e)
        {
            throw new ResourceException(e.Message);
        }
    }

    public void Dispose()
    {
        if (_zone is not null)
        {
            _zone.Leave(Options);
            _zone = null;
            _services!.Shared.Release(Name);
        }
    }
}

/// <summary>Every cache that the locations of one configuration use.</summary>
internal sealed class CacheSet : IServerResource, IMetricsSource
{
    private static readonly CacheStatus[] Statuses = [.. Enum.GetValues<CacheStatus>().Where(s => s != CacheStatus.None)];

    private readonly Dictionary<string, ZoneUse> _zones = [];
    private bool _isActive;

    /// <summary>Remembers that a location uses the zone.</summary>
    public ZoneUse Find(ZoneOptions options)
    {
        if (!_zones.TryGetValue(options.Name, out ZoneUse? zone))
        {
            _zones.Add(options.Name, zone = new ZoneUse(options));
        }

        return zone;
    }

    public void Activate(HttpServices services)
    {
        foreach (ZoneUse zone in _zones.Values)
        {
            zone.Activate(services);
        }

        _isActive = true;
    }

    public void Dispose()
    {
        _isActive = false;
        foreach (ZoneUse zone in _zones.Values)
        {
            zone.Dispose();
        }
    }

    public void WriteMetrics(MetricsText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!_isActive)
        {
            return;
        }

        text.Begin("cache_requests_total", "counter", "Requests to locations with a cache, by the way they were answered.");
        foreach (ZoneUse zone in _zones.Values)
        {
            foreach (CacheStatus status in Statuses)
            {
                text.Add(zone.Zone.CountOf(status), ("cache", zone.Options.Name), ("status", status.ToString().ToLowerInvariant()));
            }
        }

        Write("cache_entries", "gauge", "Responses in the cache.", z => z.Count);
        Write("cache_bytes", "gauge", "Bytes in the files of the cache.", z => z.Bytes);
        Write("cache_memory_bytes", "gauge", "Bytes of responses that are kept in memory.", z => z.MemoryBytes);
        Write("cache_evicted_total", "counter", "Responses that were deleted to make room for others.", z => z.Evicted);

        void Write(string name, string type, string help, Func<CacheZone, double> value)
        {
            text.Begin(name, type, help);
            foreach (ZoneUse zone in _zones.Values)
            {
                text.Add(value(zone.Zone), ("cache", zone.Options.Name));
            }
        }
    }
}
