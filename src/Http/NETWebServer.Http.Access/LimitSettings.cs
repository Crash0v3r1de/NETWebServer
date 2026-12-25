using System.Globalization;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Store;

namespace NETWebServer.Http.Access;

/// <summary>A <c>limit_req_zone</c> or <c>limit_conn_zone</c>. It gets its memory when the configuration goes live.</summary>
internal sealed class ZoneUse(ZoneId id, ValueTemplate key, long rate, ConfigLocation location) : IServerResource
{
    private ZoneRegistry? _registry;
    private LimitZone? _zone;

    public string Name => id.Name;

    public ValueTemplate Key => key;

    public ZoneKind Kind => id.Kind;

    /// <summary>Requests per 1,000 seconds.</summary>
    public long Rate => rate;

    public ConfigLocation Location => location;

    public LimitZone Zone => _zone ?? throw new InvalidOperationException("The configuration is not active.");

    public void Activate(HttpServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _zone = services.Zones.Acquire(id) ?? throw new ResourceException($"there is no room in the memory budget for zone \"{Name}\"");
        _registry = services.Zones;
    }

    public void Dispose()
    {
        _registry?.Release(id);
        _registry = null;
    }

    /// <summary>Works out the key of a request. An empty one is not limited, as in nginx.</summary>
    public bool TryGetKey(HttpExchange exchange, out UInt128 result)
    {
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(HttpExchange.MaxStoredBytes);
        try
        {
            var writer = new ByteWriter(buffer);
            key.Write(exchange, ref writer);
            if (writer.Truncated)
            {
                throw new HttpFailure(400, $"the key for zone \"{Name}\" is too long");
            }

            result = writer.Length == 0 ? default : Zone.KeyFor(writer.Written);
            return writer.Length > 0;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}

/// <summary>The zones of the <c>http</c> block, and who refers to them.</summary>
internal sealed class LimitZones : IConfigSettings
{
    private readonly Dictionary<string, ZoneUse> _zones = [];
    private readonly List<(string Name, ZoneKind Kind, ConfigLocation Location, Action<ZoneUse> Use)> _references = [];

    public static LimitZones Of(ConfigScope scope)
    {
        while (scope.Context != "http" && scope.Outer is not null)
        {
            scope = scope.Outer;
        }

        return scope.Get<LimitZones>();
    }

    public bool TryAdd(ZoneUse zone) => _zones.TryAdd(zone.Name, zone);

    /// <summary>Uses a zone that may be defined further down.</summary>
    public void Refer(string name, ZoneKind kind, ConfigLocation location, Action<ZoneUse> use) => _references.Add((name, kind, location, use));

    public void InheritFrom(IConfigSettings? outer)
    {
        foreach ((string name, ZoneKind kind, _, Action<ZoneUse> use) in _references)
        {
            if (_zones.TryGetValue(name, out ZoneUse? zone) && zone.Kind == kind)
            {
                use(zone);
            }
        }
    }

    public void Check(List<ConfigProblem> errors)
    {
        foreach ((string name, ZoneKind kind, ConfigLocation location, _) in _references)
        {
            if (!_zones.TryGetValue(name, out ZoneUse? zone) || zone.Kind != kind)
            {
                errors.Add(new ConfigProblem(location, $"there is no {kind switch { ZoneKind.Rate => "limit_req_zone", ZoneKind.Quota => "quota_zone", _ => "limit_conn_zone" }} with the name \"{name}\""));
            }
        }
    }
}

/// <summary>One <c>limit_req</c>.</summary>
internal sealed class RateLimit
{
    public ZoneUse Zone { get; set; } = null!;

    /// <summary>How many requests may wait or pass early, in units of <see cref="LimitZone.OneRequest"/>.</summary>
    public long Burst { get; set; }

    /// <summary>From which excess on requests are delayed.</summary>
    public long DelayAfter { get; set; }
}

/// <summary>One <c>limit_conn</c>.</summary>
internal sealed class ConnectionLimit
{
    public ZoneUse Zone { get; set; } = null!;

    public long Max { get; set; }
}

internal sealed class LimitSettings : IConfigSettings
{
    public List<RateLimit> Rates { get; private set; } = [];

    public List<ConnectionLimit> Connections { get; private set; } = [];

    public int? RateStatus { get; set; }

    public int? ConnectionStatus { get; set; }

    public LogLevel? RateLevel { get; set; }

    public LogLevel? ConnectionLevel { get; set; }

    public bool? RateDryRun { get; set; }

    public bool? ConnectionDryRun { get; set; }

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (LimitSettings?)outer;
        Rates = Rates.Count > 0 || from is null ? Rates : from.Rates;
        Connections = Connections.Count > 0 || from is null ? Connections : from.Connections;
        RateStatus ??= from?.RateStatus ?? 503;
        ConnectionStatus ??= from?.ConnectionStatus ?? 503;
        RateLevel ??= from?.RateLevel ?? LogLevel.Error;
        ConnectionLevel ??= from?.ConnectionLevel ?? LogLevel.Error;
        RateDryRun ??= from?.RateDryRun ?? false;
        ConnectionDryRun ??= from?.ConnectionDryRun ?? false;
    }
}

internal static class LimitDirectives
{
    public static void AddRateZone(DirectiveContext context)
    {
        string rate = context.Arg(2);
        long number = 0;
        bool perSecond = rate.EndsWith("r/s", StringComparison.Ordinal);
        if (!rate.StartsWith("rate=", StringComparison.Ordinal)
            || (!perSecond && !rate.EndsWith("r/m", StringComparison.Ordinal))
            || !ConfigValue.TryParseDigits(rate.AsSpan(5, Math.Max(rate.Length - 8, 0)), out number)
            || number is < 1 or > 1_000_000_000)
        {
            context.Error(2, $"invalid rate \"{rate}\"; an example is \"rate=10r/s\" or \"rate=30r/m\"");
        }

        AddZone(context, ZoneKind.Rate, perSecond ? number * 1000 : Math.Max(number * 1000 / 60, 1));
    }

    public static void AddConnectionZone(DirectiveContext context) => AddZone(context, ZoneKind.Concurrency, 0);

    public static void AddRate(DirectiveContext context)
    {
        var limit = new RateLimit();
        string? zone = null;
        for (int i = 0; i < context.ArgCount; i++)
        {
            string option = context.Arg(i);
            if (option.StartsWith("zone=", StringComparison.Ordinal))
            {
                zone = option[5..];
            }
            else if (option == "nodelay")
            {
                limit.DelayAfter = long.MaxValue;
            }
            else if (TryParse(option, "burst=", out long burst))
            {
                limit.Burst = burst * LimitZone.OneRequest;
            }
            else if (TryParse(option, "delay=", out long delay))
            {
                limit.DelayAfter = delay * LimitZone.OneRequest;
            }
            else
            {
                context.Error(i, $"invalid \"limit_req\" parameter \"{option}\"");
            }
        }

        if (zone is null)
        {
            context.Error("\"limit_req\" needs \"zone=\"");
            return;
        }

        context.Scope.Get<LimitSettings>().Rates.Add(limit);
        LimitZones.Of(context.Scope).Refer(zone, ZoneKind.Rate, context.Directive.Location, z => limit.Zone = z);
    }

    public static void AddConnections(DirectiveContext context)
    {
        var limit = new ConnectionLimit { Max = context.Number(1, 1, 65535) };
        context.Scope.Get<LimitSettings>().Connections.Add(limit);
        LimitZones.Of(context.Scope).Refer(context.Arg(0), ZoneKind.Concurrency, context.Directive.Location, z => limit.Zone = z);
    }

    public static LogLevel Level(DirectiveContext context)
    {
        switch (context.Arg(0))
        {
            case "info":
                return LogLevel.Info;
            case "notice":
                return LogLevel.Notice;
            case "warn":
                return LogLevel.Warning;
            case "error":
                return LogLevel.Error;
            default:
                context.Error(0, $"\"{context.Directive.Name}\" must be \"info\", \"notice\", \"warn\" or \"error\"");
                return LogLevel.Error;
        }
    }

    internal static bool TryParse(string option, string name, out long value)
    {
        value = 0;
        return option.StartsWith(name, StringComparison.Ordinal)
            && ConfigValue.TryParseDigits(option.AsSpan(name.Length), out value)
            && value <= 1_000_000_000;
    }

    internal static void AddZone(DirectiveContext context, ZoneKind kind, long rate, string prefix = "")
    {
        ValueTemplate? key = ValueTemplate.Compile(context, 0);
        string[] zone = context.Arg(1).Split(':');
        if (zone is not [['z', 'o', 'n', 'e', '=', _, ..], _] || !ConfigValue.TryParseSize(zone[1], out long bytes))
        {
            context.Error(1, string.Create(CultureInfo.InvariantCulture, $"invalid zone \"{context.Arg(1)}\"; an example is \"zone=name:10m\""));
            return;
        }

        if (bytes is < LimitZone.MinBytes or > 1L << 33)
        {
            context.Error(1, "a zone needs at least 32k and at most 8g");
            return;
        }

        if (key is not null
            && !LimitZones.Of(context.Scope).TryAdd(new ZoneUse(new ZoneId(kind, zone[0][5..], bytes, prefix + context.Arg(0)), key, rate, context.Directive.Location)))
        {
            context.Error(1, $"zone \"{zone[0][5..]}\" is defined twice");
        }
    }
}
