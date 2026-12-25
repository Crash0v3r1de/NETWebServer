using System.Net;
using System.Net.Sockets;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Net.Tls;
using NETWebServer.Php.Contracts;
using NETWebServer.Protocols.Http1;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>A group that a location uses. It exists once the configuration is active.</summary>
internal sealed class GroupUse(UpstreamSettings settings, ValueTemplate? key = null, StickyCookie? sticky = null)
{
    private UpstreamGroup? _group;

    /// <summary>What decides about the server, if the group balances by a key.</summary>
    public ValueTemplate? Key { get; } = key;

    /// <summary>The cookie that brings clients back to the same server, or null.</summary>
    public StickyCookie? Sticky { get; } = sticky;

    public UpstreamSettings Settings { get; } = settings;

    public UpstreamGroup Group => _group ?? throw new InvalidOperationException("The configuration is not active.");

    public void Activate(UpstreamServices services) => _group = new UpstreamGroup(Settings, services);

    public void Dispose() => _group?.Dispose();
}

/// <summary>Every group of servers in one configuration: from <c>upstream</c> blocks, and one for each other address.</summary>
internal sealed class UpstreamSet : IServerResource, IMetricsSource
{
    /// <summary>Addresses that come from variables, which clients may influence. More are not remembered.</summary>
    private const int MaxDynamic = 1000;

    private const long DynamicIdleMs = 60_000;

    private readonly Dictionary<string, GroupUse> _blocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GroupUse> _addresses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string, INameResolver), GroupUse> _dynamic = [];
    private readonly Dictionary<TlsClientSettings, TlsClient> _tls = [];
    private readonly HashSet<string> _folders = [];
    private readonly List<PhpPool> _pools = [];
    private UpstreamServices? _services;
    private PoolMonitor? _monitor;

    /// <summary>What the names of the numbers for monitoring begin with.</summary>
    public string MetricPrefix { get; init; } = "upstream";

    public UpstreamSet() => Requests = new ObjectPool<ProxyRequest>(() => new ProxyRequest(Requests!));

    public ObjectPool<ProxyRequest> Requests { get; }

    /// <summary>Adds an <c>upstream</c> block. Returns false if the name is taken.</summary>
    public bool TryAdd(GroupUse group) => _blocks.TryAdd(group.Settings.Name, group);

    /// <summary>Adds the group of a <c>php_pool</c>. Its name has a colon, which no <c>upstream</c> can have.</summary>
    public void Add(PhpPool pool, GroupUse group)
    {
        _blocks.Add(group.Settings.Name, group);
        if (pool.Mode != PhpMode.Standalone)
        {
            _pools.Add(pool);
        }
    }

    /// <summary>The <c>upstream</c> block or <c>php_pool</c> with this name, or null.</summary>
    public GroupUse? FindBlock(string name) => _blocks.GetValueOrDefault(name);

    /// <summary>Finds or makes the group for a <c>proxy_pass</c> without variables.</summary>
    public GroupUse Find(ProxyTarget target)
    {
        if (target.SocketPath is { } path)
        {
            return Find("", 0, $"unix:{path}", new UnixDomainSocketEndPoint(path));
        }

        if (target.Port < 0 && _blocks.TryGetValue(target.Host, out GroupUse? block))
        {
            return block;
        }

        int port = target.Port < 0 ? target.DefaultPort : target.Port;
        return Find(target.Host, port, $"{target.Host}:{port}", ProxyTarget.TryParseAddress(target.Host, port));
    }

    /// <summary>Loads certificates once for each different set of settings, so that locations can share connections.</summary>
    /// <exception cref="TlsConfigurationException">The files cannot be used.</exception>
    public TlsClient FindTls(TlsClientSettings settings)
    {
        if (!_tls.TryGetValue(settings, out TlsClient? client))
        {
            client = TlsClient.Create(settings);
            _tls.Add(settings, client);
        }

        return client;
    }

    /// <summary>Remembers a folder for request bodies, which must exist before the first request.</summary>
    public void UseFolder(string folder) => _folders.Add(folder);

    private GroupUse Find(string host, int port, string name, EndPoint? address)
    {
        if (!_addresses.TryGetValue(name, out GroupUse? found))
        {
            found = new GroupUse(new UpstreamSettings(name, [new UpstreamServer(name, address, host, port) { Resolver = new SystemResolver() }]));
            _addresses.Add(name, found);
        }

        return found;
    }

    /// <summary>Finds or makes the group for an address that a variable gave.</summary>
    /// <param name="host">The host without a port.</param>
    /// <param name="port">The port, or -1 if there was none.</param>
    /// <param name="defaultPort">The port of the scheme.</param>
    /// <param name="resolver">Looks up names.</param>
    public GroupUse? FindDynamic(string host, int port, int defaultPort, INameResolver resolver)
    {
        if (port < 0)
        {
            if (_blocks.TryGetValue(host, out GroupUse? block))
            {
                return block;
            }

            port = defaultPort;
        }

        (string, INameResolver) key = ($"{host}:{port}".ToLowerInvariant(), resolver);
        GroupUse? unused = null;
        lock (_dynamic)
        {
            if (_dynamic.TryGetValue(key, out GroupUse? found))
            {
                return found;
            }

            if (_dynamic.Count >= MaxDynamic)
            {
                ((string, INameResolver) oldKey, unused) = _dynamic.MinBy(g => g.Value.Group.LastUsed);
                if (Environment.TickCount64 - unused.Group.LastUsed < DynamicIdleMs)
                {
                    return null;
                }

                _dynamic.Remove(oldKey);
            }

            EndPoint? address = ProxyTarget.TryParseAddress(host, port);
            found = new GroupUse(new UpstreamSettings(key.Item1, [new UpstreamServer(key.Item1, address, host, port) { Resolver = resolver }]));
            found.Activate(_services!);
            _dynamic.Add(key, found);
            unused?.Dispose();
            return found;
        }
    }

    public void Activate(HttpServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        foreach (string folder in _folders)
        {
            CreateFolder(folder);
        }

        _services = new UpstreamServices(services.Buffers, services.Budget, services.Timers, services.Log, services.Secret);
        foreach (GroupUse group in _blocks.Values.Concat(_addresses.Values))
        {
            group.Activate(_services);
        }

        if (_pools.Count > 0)
        {
            _monitor = new PoolMonitor(_pools, services.Timers, services.Log);
        }
    }

    public void Dispose()
    {
        _monitor?.Dispose();
        foreach (GroupUse group in _blocks.Values.Concat(_addresses.Values))
        {
            group.Dispose();
        }

        lock (_dynamic)
        {
            foreach (GroupUse group in _dynamic.Values)
            {
                group.Dispose();
            }

            _dynamic.Clear();
        }

        foreach (TlsClient client in _tls.Values)
        {
            client.Dispose();
        }
    }

    private static void CreateFolder(string folder)
    {
        try
        {
            // Request bodies may hold passwords, so other accounts must not get in.
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(folder);
            }
            else
            {
                Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ResourceException($"cannot create the folder \"{folder}\" for request bodies: {e.Message}");
        }
    }

    public void WriteMetrics(MetricsText text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (_services is null)
        {
            return;
        }

        // Groups from variables are left out, because clients may influence their names.
        List<(string Group, PeerStatistics Peer)> all =
            [.. _blocks.Values.Concat(_addresses.Values).SelectMany(g => g.Group.Statistics.Select(p => (g.Settings.Name, p))).DistinctBy(p => (p.Name, p.p.Server))];
        Write("requests_total", "counter", "Requests sent to a server behind the proxy.", p => p.Requests);
        Write("failures_total", "counter", "Requests that a server did not answer properly.", p => p.Failures);
        Write("active_requests", "gauge", "Requests that a server is working on.", p => p.Active);
        Write("idle_connections", "gauge", "Open connections that wait for a request.", p => p.Idle);
        Write("available", "gauge", "1 if the server may get requests, 0 if it is down or has failed.", p => p.IsAvailable ? 1 : 0);

        Write("healthy", "gauge", "0 if the server has failed its health checks.", p => p.IsHealthy ? 1 : 0);
        Write("circuit_open", "gauge", "1 if the server gets no requests because it answered with errors.", p => p.IsOpen ? 1 : 0);
        WriteGroups("retries_total", "Requests that were sent to another server after one may have worked on them.", g => g.Retries);
        WriteGroups("retries_refused_total", "Requests that were not sent again because of the retry budget.", g => g.RefusedRetries);

        _monitor?.WriteMetrics(text);

        void WriteGroups(string name, string help, Func<UpstreamGroup, double> value)
        {
            text.Begin($"{MetricPrefix}_{name}", "counter", help);
            foreach (GroupUse group in _blocks.Values.Concat(_addresses.Values).DistinctBy(g => g.Settings.Name))
            {
                text.Add(value(group.Group), ("upstream", group.Settings.Name));
            }
        }

        void Write(string name, string type, string help, Func<PeerStatistics, double> value)
        {
            text.Begin($"{MetricPrefix}_{name}", type, help);
            foreach ((string group, PeerStatistics peer) in all)
            {
                text.Add(value(peer), ("upstream", group), ("server", peer.Server));
            }
        }
    }
}

/// <summary>The parts of an address such as <c>http://host:port/path</c>.</summary>
/// <param name="IsSecure">Whether TLS is used.</param>
/// <param name="Host">The host without its port, with brackets for IPv6. Empty for a local socket.</param>
/// <param name="Port">The port, or -1 if there is none.</param>
/// <param name="Authority">What the Host header says.</param>
/// <param name="Uri">The path and query, or empty.</param>
/// <param name="SocketPath">The path of a local socket, or null.</param>
internal sealed record ProxyTarget(bool IsSecure, string Host, int Port, string Authority, string Uri, string? SocketPath)
{
    public byte[] UriBytes { get; } = System.Text.Encoding.UTF8.GetBytes(Uri);

    public int DefaultPort => IsSecure ? 443 : 80;

    /// <summary>Returns null if the text is not a valid address.</summary>
    public static ProxyTarget? Parse(string text)
    {
        bool isSecure = text.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (!isSecure && !text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string rest = text[(isSecure ? 8 : 7)..];
        if (rest.StartsWith("unix:", StringComparison.Ordinal))
        {
            // http://unix:/run/app.sock:/path. On Windows the path may start with a drive and a colon.
            rest = rest[5..];
            int split = rest.IndexOf(":/", rest.Length > 2 && rest[1] == ':' ? 2 : 0, StringComparison.Ordinal);
            string path = split < 0 ? rest : rest[..split];
            string uri = split < 0 ? "" : rest[(split + 1)..];
            return path.Length == 0 || !IsUri(uri) ? null : new ProxyTarget(isSecure, "", 0, "localhost", uri, path);
        }

        int end = rest.AsSpan().IndexOfAny('/', '?');
        string authority = end < 0 ? rest : rest[..end];
        string pathAndQuery = end < 0 ? "" : rest[end..];
        if (!HttpSyntax.IsHost(System.Text.Encoding.UTF8.GetBytes(authority)) || !IsUri(pathAndQuery))
        {
            return null;
        }

        int colon = authority.EndsWith(']') ? -1 : authority.LastIndexOf(':');
        string host = colon < 0 ? authority : authority[..colon];
        int port = colon < 0 ? -1 : int.Parse(authority.AsSpan(colon + 1), System.Globalization.CultureInfo.InvariantCulture);
        return new ProxyTarget(isSecure, host, port, authority, pathAndQuery, null);
    }

    /// <summary>
    /// Reads the address of a server that does not speak HTTP, which has no path. Returns null if
    /// it is not valid.
    /// </summary>
    /// <param name="text">Such as <c>host:port</c> or <c>unix:/path</c>.</param>
    /// <param name="isSecure">Whether TLS is used.</param>
    public static ProxyTarget? ParseServer(string text, bool isSecure) =>
        Parse((isSecure ? "https://" : "http://") + text) is { Uri: "" } target ? target : null;

    /// <summary>The same for gRPC, where <c>grpcs://</c> means TLS and <c>grpc://</c> can be left out.</summary>
    public static ProxyTarget? ParseGrpc(string text) =>
        text.StartsWith("grpcs://", StringComparison.OrdinalIgnoreCase) ? ParseServer(text[8..], isSecure: true)
        : ParseServer(text.StartsWith("grpc://", StringComparison.OrdinalIgnoreCase) ? text[7..] : text, isSecure: false);

    /// <summary>The address, if the host is an IP address and not a name.</summary>
    public static EndPoint? TryParseAddress(string host, int port)
    {
        bool isIPv6 = host.StartsWith('[');
        return (isIPv6 || host.Count(c => c == '.') == 3)
            && IPAddress.TryParse(isIPv6 ? host.Trim('[', ']') : host, out IPAddress? ip)
            && ip.AddressFamily == (isIPv6 ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork)
            ? new IPEndPoint(ip, port)
            : null;
    }

    private static bool IsUri(string text) =>
        text.Length == 0 || (text[0] is '/' or '?' && HttpSyntax.IsTarget(System.Text.Encoding.UTF8.GetBytes(text)));
}
