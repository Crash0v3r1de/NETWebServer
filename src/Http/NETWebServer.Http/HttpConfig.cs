using System.Net;
using System.Net.Sockets;
using System.Text;
using NETWebServer.Configuration;

namespace NETWebServer.Http;

/// <summary>How requests to one location are handled. Never changes after it is built.</summary>
public sealed class LocationSettings
{
    internal LocationSettings(HttpCoreSettings core, IPhaseHandler[] handlers, AccessLog[] accessLogs)
    {
        Path = Encoding.UTF8.GetBytes(core.LocationPath);
        IsExact = core.LocationModifier == "=";
        Handlers = handlers;
        AccessLogs = accessLogs;
        DefaultType = core.DefaultType!;
        MaxBodyBytes = core.MaxBodyBytes!.Value == 0 ? long.MaxValue : core.MaxBodyBytes.Value;
        BodyTimeoutMs = (long)core.BodyTimeout!.Value.TotalMilliseconds;
        SendTimeoutMs = (long)core.SendTimeout!.Value.TotalMilliseconds;
        ServerTokens = core.ServerTokens!.Value;
    }

    public byte[] Path { get; }

    public bool IsExact { get; }

    /// <summary>The handlers of every phase up to content, in order.</summary>
    public IPhaseHandler[] Handlers { get; }

    public AccessLog[] AccessLogs { get; }

    public ReadOnlyMemory<byte> DefaultType { get; }

    public long MaxBodyBytes { get; }

    public long BodyTimeoutMs { get; }

    public long SendTimeoutMs { get; }

    public ServerTokens ServerTokens { get; }
}

/// <summary>One <c>server</c> block. Never changes after it is built.</summary>
public sealed class ServerSettings
{
    private readonly LocationSettings[] _exact;
    private readonly LocationSettings[] _prefixes;

    internal ServerSettings(HttpCoreSettings core, LocationSettings root, IEnumerable<LocationSettings> locations)
    {
        Name = core.ServerNames.FirstOrDefault() ?? "";
        Root = root;
        HeaderTimeoutMs = (long)core.HeaderTimeout!.Value.TotalMilliseconds;
        KeepAliveTimeoutMs = (long)core.KeepAliveTimeout!.Value.TotalMilliseconds;
        KeepAliveRequests = core.KeepAliveRequests!.Value;
        MaxHeadBytes = core.MaxHeadBytes!.Value;
        MaxHeaders = core.MaxHeaders!.Value;
        List<LocationSettings> all = [.. locations];
        _exact = [.. all.Where(l => l.IsExact)];

        // Longest first, so the first match is the best one.
        _prefixes = [.. all.Where(l => !l.IsExact).OrderByDescending(l => l.Path.Length)];
    }

    /// <summary>The first <c>server_name</c>, or empty.</summary>
    public string Name { get; }

    /// <summary>Settings for requests that match no location.</summary>
    public LocationSettings Root { get; }

    public long HeaderTimeoutMs { get; }

    /// <summary>Zero closes the connection after each response.</summary>
    public long KeepAliveTimeoutMs { get; }

    public int KeepAliveRequests { get; }

    public int MaxHeadBytes { get; }

    public int MaxHeaders { get; }

    public LocationSettings FindLocation(ReadOnlySpan<byte> path)
    {
        foreach (LocationSettings location in _exact)
        {
            if (path.SequenceEqual(location.Path))
            {
                return location;
            }
        }

        foreach (LocationSettings location in _prefixes)
        {
            if (path.StartsWith(location.Path))
            {
                return location;
            }
        }

        return Root;
    }
}

/// <summary>One address, and the servers behind it.</summary>
public sealed class HttpListenerSettings
{
    private readonly Dictionary<string, ServerSettings>.AlternateLookup<ReadOnlySpan<char>> _byName;

    internal HttpListenerSettings(IPEndPoint address, int backlog, ServerSettings defaultServer, Dictionary<string, ServerSettings> byName)
    {
        Address = address;
        Backlog = backlog;
        DefaultServer = defaultServer;
        _byName = byName.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public IPEndPoint Address { get; }

    public int Backlog { get; }

    /// <summary>Used for unknown hosts, and for everything that happens before the host is known.</summary>
    public ServerSettings DefaultServer { get; }

    /// <param name="host">A valid host without its port.</param>
    public ServerSettings FindServer(ReadOnlySpan<byte> host)
    {
        Dictionary<string, ServerSettings> all = _byName.Dictionary;
        if (all.Count == 0 || host.IsEmpty || host.Length > 255)
        {
            return DefaultServer;
        }

        // "example.com." is the same name as "example.com".
        host = host[^1] == '.' ? host[..^1] : host;
        Span<char> name = stackalloc char[host.Length];
        Ascii.ToLower(host, name, out _);
        return _byName.TryGetValue(name, out ServerSettings? server) ? server : DefaultServer;
    }
}

/// <summary>The complete <c>http</c> block, ready to use.</summary>
public sealed class HttpConfig
{
    private const int DefaultBacklog = 511;

    private HttpConfig(IReadOnlyList<HttpListenerSettings> listeners, int connectionsPerClient)
    {
        Listeners = listeners;
        ConnectionsPerClient = connectionsPerClient;
    }

    public IReadOnlyList<HttpListenerSettings> Listeners { get; }

    public int ConnectionsPerClient { get; }

    /// <summary>
    /// Builds the settings from a configuration without errors. Adds to <paramref name="errors"/>
    /// what can be checked only once everything is known. Returns null without a <c>http</c> block.
    /// </summary>
    /// <param name="config">The bound configuration.</param>
    /// <param name="features">Every feature in the server.</param>
    /// <param name="openLog">Opens an access log. Returns null when the configuration is only tested.</param>
    /// <param name="errors">Receives problems.</param>
    public static HttpConfig? Build(
        ConfigResult config, IReadOnlyList<IHttpFeature> features, Func<AccessLogSpec, AccessLog?> openLog, List<ConfigProblem> errors)
    {
        ArgumentNullException.ThrowIfNull(config);
        ConfigScope? http = config.Root.Children.FirstOrDefault(s => s.Context == "http");
        if (http is null)
        {
            return null;
        }

        http.Get<HttpCoreSettings>().UseDefaultAccessLog(config.Document.ResolvePath(Path.Combine("logs", "access.log")));
        config.Root.Inherit<HttpCoreSettings>();
        foreach (IHttpFeature feature in features)
        {
            feature.Inherit(config.Root);
        }

        var servers = new List<(ServerSettings Settings, HttpCoreSettings Core)>();
        foreach (ConfigScope scope in http.Children)
        {
            CheckLocations(scope, errors);
            LocationSettings root = BuildLocation(scope, scope, features, openLog);
            IEnumerable<LocationSettings> locations = scope.Children.Select(l => BuildLocation(scope, l, features, openLog)).ToList();
            HttpCoreSettings core = scope.Get<HttpCoreSettings>();
            if (core.Listens.Count == 0)
            {
                core.Listens.Add(new ListenSpec(new IPEndPoint(IPAddress.Any, 80), false, null, scope.Directive!.Location));
            }

            servers.Add((new ServerSettings(core, root, locations), core));
        }

        List<HttpListenerSettings> listeners = BuildListeners(servers, errors);
        return new HttpConfig(listeners, http.Get<HttpCoreSettings>().ConnectionsPerClient!.Value);
    }

    private static LocationSettings BuildLocation(
        ConfigScope server, ConfigScope location, IReadOnlyList<IHttpFeature> features, Func<AccessLogSpec, AccessLog?> openLog)
    {
        var handlers = new HandlerSet();
        foreach (IHttpFeature feature in features)
        {
            feature.AddHandlers(server, location, handlers);
        }

        HttpCoreSettings core = location.Get<HttpCoreSettings>();
        return new LocationSettings(core, handlers.ToArray(), [.. core.AccessLogs.Select(openLog).OfType<AccessLog>()]);
    }

    private static void CheckLocations(ConfigScope server, List<ConfigProblem> errors)
    {
        var seen = new HashSet<(bool Exact, string Path)>();
        foreach (ConfigScope location in server.Children)
        {
            HttpCoreSettings core = location.Get<HttpCoreSettings>();
            if (!seen.Add((core.LocationModifier == "=", core.LocationPath)))
            {
                errors.Add(new ConfigProblem(location.Directive!.Location, $"location \"{core.LocationPath}\" is defined twice"));
            }
        }
    }

    private static List<HttpListenerSettings> BuildListeners(
        List<(ServerSettings Settings, HttpCoreSettings Core)> servers, List<ConfigProblem> errors)
    {
        var listeners = new List<HttpListenerSettings>();
        var byAddress = servers
            .SelectMany(s => s.Core.Listens.Select(l => (Listen: l, s.Settings, s.Core)))
            .GroupBy(x => x.Listen.Address)
            .ToList();
        foreach (var group in byAddress)
        {
            foreach (var extra in group.Where(x => x.Listen.IsDefault).Skip(1))
            {
                errors.Add(new ConfigProblem(extra.Listen.Location, $"{group.Key} already has a default server"));
            }

            foreach (var repeated in group.GroupBy(x => x.Settings).SelectMany(g => g.Skip(1)))
            {
                errors.Add(new ConfigProblem(repeated.Listen.Location, $"this server already listens on {group.Key}"));
            }

            var byName = new Dictionary<string, ServerSettings>(StringComparer.Ordinal);
            foreach (var entry in group)
            {
                foreach (string name in entry.Core.ServerNames.Where(n => n.Length > 0 && n != "_").Select(n => n.TrimEnd('.')))
                {
                    if (!byName.TryAdd(name, entry.Settings))
                    {
                        errors.Add(new ConfigProblem(entry.Listen.Location, $"server name \"{name}\" is used twice on {group.Key}"));
                    }
                }
            }

            ServerSettings defaultServer = group.FirstOrDefault(x => x.Listen.IsDefault).Settings ?? group.First().Settings;
            int backlog = group.Select(x => x.Listen.Backlog).Max() ?? DefaultBacklog;
            listeners.Add(new HttpListenerSettings(group.Key, backlog, defaultServer, byName));
        }

        foreach (var wildcard in byAddress.Where(g => g.Key.Port != 0 && (g.Key.Address.Equals(IPAddress.Any) || g.Key.Address.Equals(IPAddress.IPv6Any))))
        {
            AddressFamily family = wildcard.Key.AddressFamily;
            foreach (var other in byAddress.Where(g => g != wildcard && g.Key.Port == wildcard.Key.Port && g.Key.AddressFamily == family))
            {
                errors.Add(new ConfigProblem(
                    other.First().Listen.Location, $"{other.Key} cannot be combined with {wildcard.Key}, which already covers it"));
            }
        }

        return listeners;
    }
}
