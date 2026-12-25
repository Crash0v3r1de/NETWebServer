using System.Net;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Net;
using NETWebServer.Net.Tls;

namespace NETWebServer.Http;

/// <summary>How requests to one location are handled. Never changes after it is built.</summary>
public sealed class LocationSettings
{
    private readonly object[] _attached;

    internal LocationSettings(HttpCoreSettings core, HandlerSet handlers, AccessLog[] accessLogs, LocationTree nested)
    {
        Path = Encoding.UTF8.GetBytes(core.LocationPath);
        Modifier = core.LocationModifier;
        Regex = core.LocationRegex;
        RegexSlots = core.LocationRegexSlots;
        IsInternal = core.IsInternal;
        ErrorPages = [.. core.ErrorPages];
        Nested = nested;
        Handlers = handlers.ToArray(core.SatisfyAny!.Value);
        HeadFilters = handlers.FiltersToArray();
        _attached = handlers.AttachedToArray();
        AccessLogs = accessLogs;
        DefaultType = core.DefaultType!;
        MaxBodyBytes = core.MaxBodyBytes!.Value == 0 ? long.MaxValue : core.MaxBodyBytes.Value;
        BodyTimeoutMs = (long)core.BodyTimeout!.Value.TotalMilliseconds;
        SendTimeoutMs = (long)core.SendTimeout!.Value.TotalMilliseconds;
        ServerTokens = core.ServerTokens!.Value;
    }

    internal IReadOnlyList<object> Attached => _attached;

    /// <summary>The settings that a feature attached to this location, or null.</summary>
    public T? Find<T>()
        where T : class => Array.Find(_attached, a => a is T) as T;

    /// <summary>Whether an <c>error_page</c> takes care of a status.</summary>
    public bool HasErrorPage(int status) => Array.Exists(ErrorPages, p => p.Status == status);

    /// <summary>The path or name after the modifier. Empty for the server itself.</summary>
    public byte[] Path { get; }

    /// <summary>The handlers from the rewrite to the content phase, in order.</summary>
    public IPhaseHandler[] Handlers { get; }

    public IHeadFilter[] HeadFilters { get; }

    public AccessLog[] AccessLogs { get; }

    public ReadOnlyMemory<byte> DefaultType { get; }

    public long MaxBodyBytes { get; }

    public long BodyTimeoutMs { get; }

    public long SendTimeoutMs { get; }

    public ServerTokens ServerTokens { get; }

    /// <summary>Whether only rewritten and redirected requests may use it.</summary>
    public bool IsInternal { get; }

    internal string Modifier { get; }

    internal ByteRegex? Regex { get; }

    internal int[] RegexSlots { get; }

    internal LocationTree Nested { get; }

    internal ErrorPageRule[] ErrorPages { get; }
}

/// <summary>What an <c>error_page</c> does for one status.</summary>
/// <param name="Status">The status it is for.</param>
/// <param name="Target">A path, <c>@name</c> or a complete URL.</param>
/// <param name="Answer">The status to answer with: null keeps the original one, zero takes the one of the page.</param>
internal sealed record ErrorPageRule(int Status, ValueTemplate Target, int? Answer);

/// <summary>The locations at one level, searched in nginx's order.</summary>
internal sealed class LocationTree
{
    // On Windows a file can be reached with any case, so a rule for /admin must also cover /ADMIN.
    private static readonly bool IgnoreCase = OperatingSystem.IsWindows();

    private readonly LocationSettings[] _exact;
    private readonly LocationSettings[] _prefixes;
    private readonly LocationSettings[] _regexes;

    public LocationTree(IEnumerable<LocationSettings> locations)
    {
        List<LocationSettings> all = [.. locations];
        _exact = [.. all.Where(l => l.Modifier == "=")];

        // Longest first, so the first match is the best one.
        _prefixes = [.. all.Where(l => l.Modifier is "" or "^~").OrderByDescending(l => l.Path.Length)];
        _regexes = [.. all.Where(l => l.Regex is not null)];
    }

    public IEnumerable<LocationSettings> All =>
        _exact.Concat(_prefixes).Concat(_regexes).SelectMany(l => l.Nested.All.Prepend(l));

    /// <summary>Returns the location for a path, or null if none matches at this level.</summary>
    public LocationSettings? Find(HttpExchange exchange) => Find(exchange, out _);

    private LocationSettings? Find(HttpExchange exchange, out bool final)
    {
        final = false;
        ReadOnlySpan<byte> path = exchange.Path;
        foreach (LocationSettings location in _exact)
        {
            if (path.Length == location.Path.Length && StartsWith(path, location.Path))
            {
                final = true;
                return location;
            }
        }

        LocationSettings? found = null;
        bool skipRegexes = false;
        foreach (LocationSettings location in _prefixes)
        {
            if (StartsWith(path, location.Path))
            {
                skipRegexes = location.Modifier == "^~";
                LocationSettings? inner = location.Nested.Find(exchange, out final);
                if (final)
                {
                    return inner;
                }

                found = inner ?? location;
                break;
            }
        }

        if (!skipRegexes)
        {
            foreach (LocationSettings location in _regexes)
            {
                if (location.Regex!.Match(exchange, path, location.RegexSlots))
                {
                    final = true;
                    return location.Nested.Find(exchange, out _) ?? location;
                }
            }
        }

        return found;
    }

    private static bool StartsWith(ReadOnlySpan<byte> path, ReadOnlySpan<byte> start) =>
        path.StartsWith(start) || (IgnoreCase && path.Length >= start.Length && PathCase.EqualsIgnoreCase(path[..start.Length], start));
}

/// <summary>Counts users from any thread.</summary>
internal sealed class UseCount
{
    private int _value;

    public int Value => Volatile.Read(ref _value);

    public void Enter() => Interlocked.Increment(ref _value);

    public void Leave() => Interlocked.Decrement(ref _value);
}

/// <summary>One <c>server</c> block. Never changes after it is built.</summary>
public sealed class ServerSettings
{
    private readonly LocationTree _locations;
    private readonly Dictionary<string, LocationSettings> _named;

    internal ServerSettings(
        HttpCoreSettings core, LocationSettings root, LocationTree locations, Dictionary<string, LocationSettings> named, IPhaseHandler[] handlers, int variables, TlsServer? tls, UseCount usage)
    {
        Name = core.ServerNames.FirstOrDefault()?.Text ?? "";
        Root = root;
        HeaderTimeoutMs = (long)core.HeaderTimeout!.Value.TotalMilliseconds;
        KeepAliveTimeoutMs = (long)core.KeepAliveTimeout!.Value.TotalMilliseconds;
        KeepAliveRequests = core.KeepAliveRequests!.Value;
        IsHttp2 = core.Http2!.Value;
        Http2MaxStreams = core.Http2MaxStreams!.Value;
        Http3MaxStreams = core.Http3MaxStreams!.Value;
        MaxHeadBytes = core.MaxHeadBytes!.Value;
        MaxHeaders = core.MaxHeaders!.Value;
        Handlers = handlers;
        VariableCount = variables;
        Usage = usage;
        Tls = tls;
        _locations = locations;
        _named = named;
    }

    /// <summary>The first <c>server_name</c>, or empty.</summary>
    public string Name { get; }

    /// <summary>Settings for requests that match no location.</summary>
    public LocationSettings Root { get; }

    /// <summary>The handlers that run before the location is chosen.</summary>
    public IPhaseHandler[] Handlers { get; }

    public int VariableCount { get; }

    /// <summary>Work for this configuration that goes on without a client.</summary>
    internal UseCount Usage { get; }

    /// <summary>The certificate and rules for TLS, or null if the server uses none.</summary>
    public TlsServer? Tls { get; }

    public long HeaderTimeoutMs { get; }

    /// <summary>Zero closes the connection after each response.</summary>
    public long KeepAliveTimeoutMs { get; }

    public int KeepAliveRequests { get; }

    /// <summary>Whether clients may use HTTP/2. Without TLS the default server of the address decides.</summary>
    public bool IsHttp2 { get; }

    /// <summary>How many requests of one HTTP/2 connection may be in progress.</summary>
    public int Http2MaxStreams { get; }

    /// <summary>The same for HTTP/3.</summary>
    public int Http3MaxStreams { get; }

    public int MaxHeadBytes { get; }

    public int MaxHeaders { get; }

    internal IEnumerable<LocationSettings> AllLocations => _locations.All.Concat(_named.Values).Append(Root);

    /// <summary>Finds the location for the exchange's current path. A regular expression also stores its groups.</summary>
    public LocationSettings FindLocation(HttpExchange exchange) => _locations.Find(exchange) ?? Root;

    /// <summary>Finds a location such as <c>@name</c>. The configuration check makes sure that fixed names exist.</summary>
    internal LocationSettings? FindNamed(string name) => _named.GetValueOrDefault(name);
}

/// <summary>One address, and the servers behind it.</summary>
public sealed class HttpListenerSettings
{
    private readonly HostNames<ServerSettings> _byName;

    internal HttpListenerSettings(
        IPEndPoint address, int backlog, bool isSsl, bool isQuic, IReadOnlyList<AddressRange>? loadBalancers, ServerSettings defaultServer, HostNames<ServerSettings> byName)
    {
        LoadBalancers = loadBalancers;
        Address = address;
        Backlog = backlog;
        IsSsl = isSsl;
        IsQuic = isQuic;
        DefaultServer = defaultServer;
        _byName = byName;
    }

    public IPEndPoint Address { get; }

    public int Backlog { get; }

    /// <summary>Whether clients must use TLS.</summary>
    public bool IsSsl { get; }

    /// <summary>Whether it is for HTTP/3 over QUIC and not for TCP.</summary>
    public bool IsQuic { get; }

    /// <summary>
    /// Who may connect, when every connection must start with a header of the PROXY protocol.
    /// Null if connections come without one.
    /// </summary>
    public IReadOnlyList<AddressRange>? LoadBalancers { get; }

    /// <summary>Used for unknown hosts, and for everything that happens before the host is known.</summary>
    public ServerSettings DefaultServer { get; }

    /// <summary>Finds the certificate for the name in a TLS handshake.</summary>
    public TlsServer? FindTls(string? name) =>
        ((name is null ? null : _byName.Find(Encoding.ASCII.GetBytes(name), null)) ?? DefaultServer).Tls;

    /// <param name="host">A valid host without its port.</param>
    /// <param name="exchange">Receives the groups of a regular expression.</param>
    public ServerSettings FindServer(ReadOnlySpan<byte> host, HttpExchange exchange) => _byName.Find(host, exchange) ?? DefaultServer;
}

/// <summary>The complete <c>http</c> block, ready to use.</summary>
public sealed class HttpConfig : IDisposable
{
    private const int DefaultBacklog = 511;

    private readonly IDisposable[] _resources;
    private readonly UseCount _usage;

    private readonly AddressRange[] _trustedProxies;

    private HttpConfig(IReadOnlyList<HttpListenerSettings> listeners, int connectionsPerClient, AddressRange[] trustedProxies, IDisposable[] resources, UseCount usage)
    {
        _trustedProxies = trustedProxies;
        _resources = resources;
        _usage = usage;
        Listeners = listeners;
        ConnectionsPerClient = connectionsPerClient;
    }

    public IReadOnlyList<HttpListenerSettings> Listeners { get; }

    public int ConnectionsPerClient { get; }

    /// <summary>Whether something uses the configuration without a client, such as a mirrored request. It must not be disposed then.</summary>
    public bool IsInUse => _usage.Value > 0;

    /// <summary>The certificates in use, for monitoring when they end.</summary>
    public IEnumerable<(string Subject, DateTime NotAfter)> Certificates =>
        _resources.OfType<TlsServer>().Where(s => s.NotAfter is not null).Select(s => (s.Subject, s.NotAfter!.Value));

    /// <summary>Whether an address is a load balancer, which connects for many clients.</summary>
    public bool IsTrustedProxy(ClientAddress address) => RealIpSettings.Contains(_trustedProxies, address);

    /// <summary>Adds the numbers of features that have their own.</summary>
    public void WriteMetrics(MetricsText text)
    {
        foreach (IMetricsSource source in _resources.OfType<IMetricsSource>())
        {
            source.WriteMetrics(text);
        }
    }

    /// <summary>Gets what the locations need to serve requests. Dispose the configuration also if this fails.</summary>
    /// <exception cref="ResourceException">Something is not available.</exception>
    public void Activate(HttpServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        foreach (TlsServer server in _resources.OfType<TlsServer>().Where(s => s.NotAfter < DateTime.Now.AddDays(14)))
        {
            services.Log.Write(Logging.LogLevel.Warning, Logging.LogEvent.CertificateExpires,
                $"the certificate for \"{server.Subject}\" {(server.NotAfter < DateTime.Now ? "ended" : "ends")} on {server.NotAfter:yyyy-MM-dd}");
        }

        foreach (IServerResource resource in _resources.OfType<IServerResource>())
        {
            resource.Activate(services);
        }
    }

    /// <summary>Frees what the locations hold, such as open files. Call it when no request uses the settings any more.</summary>
    public void Dispose()
    {
        foreach (IDisposable resource in _resources)
        {
            resource.Dispose();
        }
    }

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
        config.Root.Inherit<TlsSettings>();
        config.Root.Inherit<RealIpSettings>();
        foreach (IHttpFeature feature in features)
        {
            feature.UseDocument(config.Document, config.Root);
            feature.Inherit(config.Root);
        }

        HttpVariables variables = http.Get<HttpVariables>();
        foreach (IHttpFeature feature in features)
        {
            feature.DefineVariables(variables);
            feature.Check(config.Root, errors);
        }

        variables.Check(errors);
        if (errors.Count > 0)
        {
            return null;
        }

        var usage = new UseCount();
        var servers = new List<BuiltServer>();
        try
        {
            BuildServers(http, features, openLog, variables.Count, usage, servers, errors);
        }
        catch
        {
            servers.ForEach(s => s.Settings.Tls?.Dispose());
            throw;
        }

        List<HttpListenerSettings> listeners = BuildListeners(servers, errors);
        IDisposable[] resources =
        [
            .. servers.SelectMany(s => s.Settings.AllLocations).SelectMany(l => l.Attached).OfType<IDisposable>().Distinct(),
            .. servers.Select(s => s.Settings.Tls).OfType<TlsServer>(),
        ];
        AddressRange[] trusted = [.. servers.SelectMany(s => s.RealIp.Trusted).Distinct()];
        return new HttpConfig(listeners, http.Get<HttpCoreSettings>().ConnectionsPerClient!.Value, trusted, resources, usage);
    }

    private static void BuildServers(
        ConfigScope http,
        IReadOnlyList<IHttpFeature> features,
        Func<AccessLogSpec, AccessLog?> openLog,
        int variables,
        UseCount usage,
        List<BuiltServer> servers,
        List<ConfigProblem> errors)
    {
        foreach (ConfigScope scope in http.Children.Where(c => c.Context == "server"))
        {
            CheckLocations(scope, scope, errors);
            LocationSettings Build(ConfigScope location) => BuildLocation(scope, location, features, openLog, errors);
            LocationSettings root = Build(scope);
            var tree = new LocationTree(PlainLocations(scope).Select(Build).ToList());
            Dictionary<string, LocationSettings> named = Locations(scope)
                .Where(l => l.Get<HttpCoreSettings>().LocationModifier == "@")
                .DistinctBy(l => l.Get<HttpCoreSettings>().LocationPath)
                .ToDictionary(l => l.Get<HttpCoreSettings>().LocationPath, Build);
            var handlers = new HandlerSet();
            RealIpSettings realIp = scope.Get<RealIpSettings>();
            if (realIp.Trusted.Count > 0)
            {
                handlers.Add(Phase.PostRead, new RealIpHandler(realIp));
            }

            foreach (IHttpFeature feature in features)
            {
                feature.AddServerHandlers(scope, handlers);
            }

            HttpCoreSettings core = scope.Get<HttpCoreSettings>();
            if (core.Listens.Count == 0)
            {
                core.Listens.Add(new ListenSpec(new IPEndPoint(IPAddress.Any, 80), false, false, null, scope.Directive!.Location));
            }

            string? quic = core.Http3!.Value && core.Listens.Exists(l => l.Quic) ? "h3" : null;
            TlsServer? tls = (core.Listens.Find(l => l.Quic) ?? core.Listens.Find(l => l.Ssl)) is { } secure
                ? scope.Get<TlsSettings>().Load(secure.Location, core.Http2!.Value ? ["h2", "http/1.1"] : ["http/1.1"], errors, quic)
                : null;
            servers.Add(new BuiltServer(new ServerSettings(core, root, tree, named, handlers.ToArray(), variables, tls, usage), core, realIp));
        }
    }

    private static IEnumerable<ConfigScope> Locations(ConfigScope scope) => scope.Children.Where(c => c.Context == "location");

    private static IEnumerable<ConfigScope> PlainLocations(ConfigScope scope) =>
        Locations(scope).Where(l => l.Get<HttpCoreSettings>().LocationModifier != "@");

    private static LocationSettings BuildLocation(
        ConfigScope server, ConfigScope location, IReadOnlyList<IHttpFeature> features, Func<AccessLogSpec, AccessLog?> openLog, List<ConfigProblem> errors)
    {
        var handlers = new HandlerSet();
        foreach (IHttpFeature feature in features)
        {
            feature.AddHandlers(server, location, handlers);
        }

        HttpCoreSettings core = location.Get<HttpCoreSettings>();
        HttpCoreSettings outer = server.Get<HttpCoreSettings>();
        if (outer.Http3!.Value && outer.Http3Advertise!.Value && outer.Listens.Find(l => l.Quic && l.Address.Port != 0) is { } quic)
        {
            handlers.AddFilter(FilterOrder.Headers, new Http3Advertisement(quic.Address.Port));
        }

        foreach (ErrorPageRule rule in core.ErrorPages.Where(p => p.Target.IsConstant && p.Target.Prefix.StartsWith("@"u8)))
        {
            CheckNamed(server, Encoding.UTF8.GetString(rule.Target.Constant.Span), location.Directive!.Location, errors);
        }

        LocationTree nested = new(location == server ? [] : PlainLocations(location)
            .Select(l => BuildLocation(server, l, features, openLog, errors)).ToList());
        return new LocationSettings(core, handlers, [.. core.AccessLogs.Select(openLog).OfType<AccessLog>()], nested);
    }

    /// <summary>Reports an error if a server has no location with this name, such as <c>@name</c>.</summary>
    public static void CheckNamed(ConfigScope server, string name, ConfigLocation location, List<ConfigProblem> errors)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(errors);
        if (!Locations(server).Any(l => l.Get<HttpCoreSettings>().LocationPath == name))
        {
            errors.Add(new ConfigProblem(location, $"there is no location \"{name}\" in this server"));
        }
    }

    private static void CheckLocations(ConfigScope server, ConfigScope scope, List<ConfigProblem> errors)
    {
        HttpCoreSettings? outer = scope == server ? null : scope.Get<HttpCoreSettings>();
        var seen = new HashSet<string>();
        foreach (ConfigScope location in Locations(scope))
        {
            HttpCoreSettings core = location.Get<HttpCoreSettings>();
            string kind = core.LocationModifier is "^~" ? "" : core.LocationModifier;
            string? problem = null;
            if (!seen.Add($"{kind} {core.LocationPath}"))
            {
                problem = $"location \"{core.LocationPath}\" is defined twice";
            }
            else if (outer is not null && core.LocationModifier == "@")
            {
                problem = "a named location can be only at the level of the server";
            }
            else if (outer is not null && outer.LocationModifier is "=" or "@")
            {
                problem = $"location \"{core.LocationPath}\" cannot be inside the exact or named location \"{outer!.LocationPath}\"";
            }
            else if (outer is not null && outer.LocationRegex is null && core.LocationRegex is null
                && !core.LocationPath.StartsWith(outer.LocationPath, StringComparison.Ordinal))
            {
                problem = $"location \"{core.LocationPath}\" is outside of location \"{outer.LocationPath}\"";
            }

            if (problem is not null)
            {
                errors.Add(new ConfigProblem(location.Directive!.Location, problem));
            }

            CheckLocations(server, location, errors);
        }
    }

    private sealed record BuiltServer(ServerSettings Settings, HttpCoreSettings Core, RealIpSettings RealIp);

    private static List<HttpListenerSettings> BuildListeners(List<BuiltServer> servers, List<ConfigProblem> errors)
    {
        var listeners = new List<HttpListenerSettings>();
        var byAddress = servers
            .SelectMany(s => s.Core.Listens.Select(l => (Listen: l, s.Settings, s.Core, s.RealIp)))
            .GroupBy(x => (x.Listen.Address, x.Listen.Quic))
            .ToList();
        foreach (var group in byAddress)
        {
            foreach (var extra in group.Where(x => x.Listen.IsDefault).Skip(1))
            {
                errors.Add(new ConfigProblem(extra.Listen.Location, $"{group.Key.Address} already has a default server"));
            }

            foreach (var repeated in group.GroupBy(x => x.Settings).SelectMany(g => g.Skip(1)))
            {
                errors.Add(new ConfigProblem(repeated.Listen.Location, $"this server already listens on {group.Key.Address}"));
            }

            bool ssl = group.First().Listen.Ssl;
            foreach (var different in group.Where(x => x.Listen.Ssl != ssl).Take(1))
            {
                errors.Add(new ConfigProblem(different.Listen.Location, $"every server on {group.Key.Address} must use \"ssl\", or none"));
            }

            bool proxyProtocol = group.First().Listen.ProxyProtocol;
            foreach (var different in group.Where(x => x.Listen.ProxyProtocol != proxyProtocol).Take(1))
            {
                errors.Add(new ConfigProblem(different.Listen.Location, $"every server on {group.Key.Address} must use \"proxy_protocol\", or none"));
            }

            var byName = new HostNames<ServerSettings>();
            foreach (var entry in group)
            {
                foreach (HostName name in entry.Core.ServerNames.Where(n => n.Text is not ("" or "_")))
                {
                    if (!byName.Add(name, entry.Settings))
                    {
                        errors.Add(new ConfigProblem(entry.Listen.Location, $"server name \"{name.Text}\" is used twice on {group.Key.Address}"));
                    }
                }
            }

            var first = group.Where(x => x.Listen.IsDefault).Append(group.First()).First();
            if (proxyProtocol && first.RealIp.Trusted.Count == 0)
            {
                errors.Add(new ConfigProblem(
                    first.Listen.Location, "\"proxy_protocol\" needs \"set_real_ip_from\" with the addresses of the load balancers; any other client could claim to be somebody else"));
            }

            int backlog = group.Select(x => x.Listen.Backlog).Max() ?? DefaultBacklog;
            listeners.Add(new HttpListenerSettings(group.Key.Address, backlog, ssl, group.Key.Quic, proxyProtocol ? first.RealIp.Trusted : null, first.Settings, byName));
        }

        foreach (var wildcard in byAddress.Where(g => g.Key.Address.Port != 0 && (g.Key.Address.Address.Equals(IPAddress.Any) || g.Key.Address.Address.Equals(IPAddress.IPv6Any))))
        {
            IPEndPoint address = wildcard.Key.Address;
            foreach (var other in byAddress.Where(g => g != wildcard && g.Key.Quic == wildcard.Key.Quic && g.Key.Address.Port == address.Port && g.Key.Address.AddressFamily == address.AddressFamily))
            {
                errors.Add(new ConfigProblem(
                    other.First().Listen.Location, $"{other.Key.Address} cannot be combined with {address}, which already covers it"));
            }
        }

        return listeners;
    }
}
