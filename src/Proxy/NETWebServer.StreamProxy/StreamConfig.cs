using System.Net;
using NETWebServer.Configuration;
using NETWebServer.Http;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Net.Tls;
using NETWebServer.Proxy;
using NETWebServer.Upstream;

namespace NETWebServer.StreamProxy;

/// <summary>One address of a <c>stream</c> block. Never changes after it is built.</summary>
public sealed class StreamListenerSettings
{
    internal StreamListenerSettings(IPEndPoint address, int backlog, StreamRoute route)
    {
        Address = address;
        Backlog = backlog;
        Route = route;
    }

    public IPEndPoint Address { get; }

    public int Backlog { get; }

    internal StreamRoute Route { get; }
}

/// <summary>What happens to the clients of one address.</summary>
internal sealed class StreamRoute
{
    /// <summary>Who may connect, when every connection must start with a header of the PROXY protocol, or null.</summary>
    public IReadOnlyList<AddressRange>? LoadBalancers { get; init; }

    /// <summary>The certificate, or null for connections without TLS.</summary>
    public TlsServer? Tls { get; init; }

    public required StreamSettings Settings { get; init; }

    public required AddressRules Rules { get; init; }

    public required IReadOnlyList<StreamLog> Logs { get; init; }

    public required UpstreamSet Upstreams { get; init; }

    public required IReadOnlyDictionary<UpstreamSettings, StreamTemplate> HashKeys { get; init; }

    /// <summary>The servers, or null if a variable decides.</summary>
    public GroupUse? Servers { get; init; }

    /// <summary>The host in <c>proxy_pass</c>, or empty if a variable decides.</summary>
    public string TargetHost { get; init; } = "";

    public TlsClient? ServerTls { get; init; }

    /// <summary>Looks up names that come from variables.</summary>
    public required INameResolver Resolver { get; init; }
}

/// <summary>The complete <c>stream</c> block, ready to use.</summary>
public sealed class StreamConfig : IDisposable
{
    private const int DefaultBacklog = 511;

    private readonly UpstreamSet _upstreams = new() { MetricPrefix = "stream_upstream" };
    private readonly Dictionary<UpstreamSettings, StreamTemplate> _hashKeys = new(ReferenceEqualityComparer.Instance);
    private readonly List<StreamListenerSettings> _listeners = [];
    private readonly HashSet<TlsServer> _tls = [];
    private readonly HashSet<AddressRange> _trusted = [];
    private IReadOnlyCollection<StreamZone> _zones = [];

    private StreamConfig()
    {
    }

    public static IReadOnlyList<DirectiveSpec> Directives => StreamSettings.Directives;

    public IReadOnlyList<StreamListenerSettings> Listeners => _listeners;

    public int ConnectionsPerClient { get; private set; }

    /// <summary>The certificates in use, for monitoring when they end.</summary>
    public IEnumerable<(string Subject, DateTime NotAfter)> Certificates =>
        _tls.Where(s => s.NotAfter is not null).Select(s => (s.Subject, s.NotAfter!.Value));

    /// <summary>Whether an address is a load balancer, which connects for many clients.</summary>
    public bool IsTrustedProxy(ClientAddress address) => RealIpSettings.Contains([.. _trusted], address);

    public void WriteMetrics(MetricsText text) => _upstreams.WriteMetrics(text);

    /// <summary>Gets what the servers need. Dispose the configuration also if this fails.</summary>
    /// <exception cref="ResourceException">Something is not available.</exception>
    public void Activate(HttpServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        foreach (TlsServer server in _tls.Where(s => s.NotAfter < DateTime.Now.AddDays(14)))
        {
            services.Log.Write(LogLevel.Warning, LogEvent.CertificateExpires,
                $"the certificate for \"{server.Subject}\" {(server.NotAfter < DateTime.Now ? "ended" : "ends")} on {server.NotAfter:yyyy-MM-dd}");
        }

        foreach (StreamZone zone in _zones)
        {
            zone.Activate(services);
        }

        _upstreams.Activate(services);
    }

    /// <summary>Call it when no session uses the settings any more.</summary>
    public void Dispose()
    {
        foreach (IDisposable resource in (IEnumerable<IDisposable>)[_upstreams, .. _zones, .. _tls])
        {
            resource.Dispose();
        }
    }

    /// <summary>
    /// Builds the settings from a configuration without errors. Returns null without a
    /// <c>stream</c> block, or with new errors.
    /// </summary>
    /// <param name="config">The bound configuration.</param>
    /// <param name="openLog">Opens a log. Returns null when the configuration is only tested.</param>
    /// <param name="errors">Receives problems.</param>
    public static StreamConfig? Build(ConfigResult config, Func<string, LogOverflow, LogChannel?> openLog, List<ConfigProblem> errors)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(openLog);
        ArgumentNullException.ThrowIfNull(errors);
        ConfigScope[] blocks = [.. config.Root.Children.Where(s => s.Context == "stream")];
        if (blocks is not [var stream, ..])
        {
            return null;
        }

        StreamVariables variables = stream.Get<StreamVariables>();
        stream.Get<StreamSettings>().UseDefaultLog(config.Document.ResolvePath(Path.Combine("logs", "stream.log")), variables, stream.Directive!.Location);
        config.Root.Inherit<StreamSettings>();
        config.Root.Inherit<TlsSettings>();
        config.Root.Inherit<RealIpSettings>();
        config.Root.Inherit<AddressRules>();
        config.Root.Inherit<ResolverConfig>();
        variables.Check(errors);
        stream.Get<StreamZones>().Check(errors);
        var built = new StreamConfig { ConnectionsPerClient = stream.Get<StreamSettings>().ConnectionsPerClient!.Value };
        try
        {
            foreach (ConfigScope block in stream.Children.Where(s => s.Context == "stream/upstream"))
            {
                built.AddGroup(block, errors);
            }

            foreach (ConfigScope server in stream.Children.Where(s => s.Context == "stream/server"))
            {
                built.AddServer(server, openLog, errors);
            }

            built._zones = stream.Get<StreamZones>().All;
        }
        catch
        {
            built.Dispose();
            throw;
        }

        if (errors.Count > 0)
        {
            built.Dispose();
            return null;
        }

        return built;
    }

    private void AddGroup(ConfigScope block, List<ConfigProblem> errors)
    {
        ConfigDirective line = block.Directive!;
        UpstreamConfig config = block.Get<UpstreamConfig>();
        config.Check(block, errors);
        var group = new GroupUse(config.Build(line.Arg(0), block, _upstreams, errors));
        if (block.Get<StreamHash>().Key is { } key)
        {
            _hashKeys.Add(group.Settings, key);
        }

        if (!_upstreams.TryAdd(group))
        {
            errors.Add(new ConfigProblem(line.Location, $"upstream \"{line.Arg(0)}\" exists already"));
        }
    }

    private void AddServer(ConfigScope scope, Func<string, LogOverflow, LogChannel?> openLog, List<ConfigProblem> errors)
    {
        StreamSettings settings = scope.Get<StreamSettings>();
        ConfigLocation location = scope.Directive!.Location;
        if (settings.Pass is not { } pass)
        {
            errors.Add(new ConfigProblem(location, "a server in a \"stream\" block needs \"proxy_pass\""));
            return;
        }

        if (settings.Listens.Count == 0)
        {
            errors.Add(new ConfigProblem(location, "a server in a \"stream\" block needs \"listen\" with a port"));
        }

        ProxyTarget? target = settings.DynamicTarget is null ? ProxyTarget.ParseServer(pass.Arg(0), isSecure: false) : null;
        if (target is { Port: < 0, SocketPath: null } && _upstreams.FindBlock(target.Host) is null)
        {
            errors.Add(new ConfigProblem(pass.Location, $"there is no upstream \"{target.Host}\" in the \"stream\" block; any other address needs a port"));
            return;
        }

        IReadOnlyList<AddressRange> trusted = scope.Get<RealIpSettings>().Trusted;
        _trusted.UnionWith(trusted);
        TlsClient? serverTls = settings.ServerTls!.Value ? LoadTls(settings, pass, errors) : null;
        TlsServer? tls = null;
        if (settings.Listens.Find(l => l.Ssl) is { } secure)
        {
            tls = scope.Get<TlsSettings>().Load(secure.Location, settings.Alpn!, errors);
            if (tls is not null)
            {
                _tls.Add(tls);
            }

            if (settings.Preread!.Value)
            {
                errors.Add(new ConfigProblem(secure.Location, "\"ssl_preread\" reads the name from TLS that goes on to the server behind; it cannot be combined with \"listen\" with \"ssl\""));
            }
        }

        List<StreamLog> logs = [];
        foreach (StreamLogSpec spec in settings.Logs)
        {
            if (openLog(spec.Target.Path, spec.Target.Overflow) is { } channel)
            {
                logs.Add(new StreamLog(spec.Format, spec.Escaping, spec.Condition, channel));
            }
        }

        foreach (ListenSpec listen in settings.Listens)
        {
            if (listen.ProxyProtocol && trusted.Count == 0)
            {
                errors.Add(new ConfigProblem(
                    listen.Location, "\"proxy_protocol\" needs \"set_real_ip_from\" with the addresses of the load balancers; any other client could claim to be somebody else"));
            }

            if (_listeners.Exists(l => l.Address.Equals(listen.Address)))
            {
                errors.Add(new ConfigProblem(listen.Location, $"{listen.Address} is already used by a server in the \"stream\" block"));
                continue;
            }

            _listeners.Add(new StreamListenerSettings(listen.Address, listen.Backlog ?? DefaultBacklog, new StreamRoute
            {
                LoadBalancers = listen.ProxyProtocol ? trusted : null,
                Tls = listen.Ssl ? tls : null,
                Settings = settings,
                Rules = scope.Get<AddressRules>(),
                Logs = logs,
                Upstreams = _upstreams,
                HashKeys = _hashKeys,
                Servers = target is null ? null : _upstreams.Find(target),
                TargetHost = target?.Host ?? "",
                ServerTls = serverTls,
                Resolver = scope.Get<ResolverConfig>().Resolver,
            }));
        }
    }

    private TlsClient? LoadTls(StreamSettings settings, ConfigDirective line, List<ConfigProblem> errors)
    {
        try
        {
            return _upstreams.FindTls(settings.TlsClient);
        }
        catch (TlsConfigurationException e)
        {
            errors.Add(new ConfigProblem(line.Location, e.Message));
            return null;
        }
    }
}
