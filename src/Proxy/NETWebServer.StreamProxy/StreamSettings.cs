using System.Security.Authentication;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Http;
using NETWebServer.Logging;
using NETWebServer.Net.Tls;
using NETWebServer.Proxy;
using NETWebServer.Store;
using NETWebServer.Upstream;

namespace NETWebServer.StreamProxy;

/// <summary>An <c>access_log</c> before its file is opened.</summary>
internal sealed record StreamLogSpec(LogTarget Target, StreamTemplate Format, LogEscaping Escaping, StreamTemplate? Condition);

/// <summary>The directives of a <c>stream</c> block and the servers in it.</summary>
internal sealed class StreamSettings : IConfigSettings
{
    private const string DefaultFormat = "$remote_addr [$time_local] $protocol $status $bytes_sent $bytes_received $session_time \"$upstream_addr\"";
    private const string Block = "stream";
    private const string Server = "stream/server";

    private static readonly string[] Both = [Block, Server];
    private static readonly string[] Inside = [Server];

    private readonly Dictionary<string, (StreamTemplate Format, LogEscaping Escaping)> _formats = [];
    private List<StreamLogSpec>? _logs;
    private bool _logOff;

    private string? _certificate;
    private string? _key;
    private string? _passwords;
    private string? _authorities;
    private bool? _verify;
    private int? _depth;
    private SslProtocols? _protocols;
    private bool? _resume;

    public static IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new(Block, [ConfigBinder.Main], 0, 0, _ => { }) { Opens = Block },
        new("server", [Block], 0, 0, _ => { }) { Opens = Server, Repeatable = true },
        new("listen", Inside, 1, 8, AddListen) { Repeatable = true },
        new("connections_per_client", [Block], 1, 1, c => Of(c).ConnectionsPerClient = (int)c.Number(0, 0, 1_000_000)),
        new("allow", Both, 1, 1, c => AddressRules.Add(c, allow: true)) { Repeatable = true },
        new("deny", Both, 1, 1, c => AddressRules.Add(c, allow: false)) { Repeatable = true },
        new("limit_conn_zone", [Block], 2, 2, StreamZones.Add) { Repeatable = true },
        new("limit_conn", Both, 2, 2, AddLimit) { Repeatable = true },
        new("log_format", [Block], 2, 64, AddFormat) { Repeatable = true },
        new("access_log", Both, 1, 4, AddLog) { Repeatable = true },
        new("map", [Block], 2, 2, StreamMap.Apply) { HasEntries = true, Repeatable = true },
        new("proxy_protocol_timeout", Both, 1, 1, c => Of(c).PrefaceTimeout = Timeout(c)),
        new("ssl_handshake_timeout", Both, 1, 1, c => Of(c).HandshakeTimeout = Timeout(c)),
        new("ssl_preread", Both, 1, 1, c => Of(c).Preread = c.Flag(0)),
        new("preread_timeout", Both, 1, 1, c => Of(c).PrereadTimeout = Timeout(c)),
        new("ssl_alpn", Both, 1, 16, SetAlpn),
        DirectiveSpec.NotNeeded("tcp_nodelay", Both, flag: true),
        new("proxy_pass", Inside, 1, 1, SetPass),
        new("proxy_timeout", Both, 1, 1, c => Of(c).IdleTimeout = Timeout(c)),
        new("proxy_connect_timeout", Both, 1, 1, c => Of(c).ConnectTimeout = Timeout(c)),
        new("proxy_half_close", Both, 1, 1, c => Of(c).HalfClose = c.Flag(0)),
        new("proxy_protocol", Both, 1, 1, c => Of(c).SendPreface = c.Flag(0)),
        new("proxy_next_upstream", Both, 1, 1, c => Of(c).TryNext = c.Flag(0)),
        new("proxy_next_upstream_tries", Both, 1, 1, c => Of(c).MaxTries = (int)c.Number(0, 0, 1000)),
        new("proxy_next_upstream_timeout", Both, 1, 1, c => Of(c).TriesTimeout = c.Time(0)),
        new("proxy_ssl", Both, 1, 1, c => Of(c).ServerTls = c.Flag(0)),
        new("proxy_ssl_certificate", Both, 1, 1, c => Of(c)._certificate = TlsSettings.CertificatePath(c)),
        new("proxy_ssl_certificate_key", Both, 1, 1, c => Of(c)._key = TlsSettings.KeyPath(c)),
        new("proxy_ssl_password_file", Both, 1, 1, c => Of(c)._passwords = TlsSettings.PasswordPath(c)),
        new("proxy_ssl_trusted_certificate", Both, 1, 1, c => Of(c)._authorities = c.Document.ResolveConfigPath(c.Arg(0))),
        new("proxy_ssl_verify", Both, 1, 1, c => Of(c)._verify = ProxyConfig.ReadVerify(c)),
        new("proxy_ssl_verify_depth", Both, 1, 1, c => Of(c)._depth = (int)c.Number(0, 0, 10)),
        new("proxy_ssl_name", Both, 1, 1, c => Of(c).ServerTlsName = StreamTemplate.Compile(c, 0)),
        new("proxy_ssl_server_name", Both, 1, 1, ProxyConfig.CheckServerName),
        new("proxy_ssl_protocols", Both, 1, 6, c => Of(c)._protocols = TlsSettings.ReadProtocols(c)),
        new("proxy_ssl_session_reuse", Both, 1, 1, c => Of(c)._resume = c.Flag(0)),
        .. TlsSettings.DirectivesFor(Block, Server),
        .. RealIpSettings.TrustDirectives(Block, Server),
        .. UpstreamConfig.StreamDirectives,
        new("hash", ["stream/upstream"], 1, 2, StreamHash.Set),
    ];

    public List<ListenSpec> Listens { get; } = [];

    /// <summary>The <c>proxy_pass</c> line of the block, or null.</summary>
    public ConfigDirective? Pass { get; private set; }

    /// <summary>The address with variables in it, or null.</summary>
    public StreamTemplate? DynamicTarget { get; private set; }

    public List<StreamLimit> Limits { get; private set; } = [];

    public IReadOnlyList<StreamLogSpec> Logs => _logOff ? [] : _logs ?? [];

    public int? ConnectionsPerClient { get; private set; }

    public TimeSpan? PrefaceTimeout { get; private set; }

    public TimeSpan? HandshakeTimeout { get; private set; }

    public bool? Preread { get; private set; }

    public TimeSpan? PrereadTimeout { get; private set; }

    public IReadOnlyList<string>? Alpn { get; private set; }

    public TimeSpan? IdleTimeout { get; private set; }

    public TimeSpan? ConnectTimeout { get; private set; }

    public bool? HalfClose { get; private set; }

    /// <summary>Whether to tell the server who the client is.</summary>
    public bool? SendPreface { get; private set; }

    public bool? TryNext { get; private set; }

    /// <summary>Zero means no limit.</summary>
    public int? MaxTries { get; private set; }

    /// <summary>Zero means no limit.</summary>
    public TimeSpan? TriesTimeout { get; private set; }

    /// <summary>Whether to use TLS to the server.</summary>
    public bool? ServerTls { get; private set; }

    /// <summary>The name that the server's certificate must be for. Null takes it from <c>proxy_pass</c>.</summary>
    public StreamTemplate? ServerTlsName { get; private set; }

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (StreamSettings?)outer;
        Limits = Limits.Count > 0 || from is null ? Limits : from.Limits;
        ConnectionsPerClient ??= from?.ConnectionsPerClient ?? 256;
        PrefaceTimeout ??= from?.PrefaceTimeout ?? TimeSpan.FromSeconds(15);
        HandshakeTimeout ??= from?.HandshakeTimeout ?? TimeSpan.FromSeconds(15);
        Preread ??= from?.Preread ?? false;
        PrereadTimeout ??= from?.PrereadTimeout ?? TimeSpan.FromSeconds(30);
        Alpn ??= from?.Alpn ?? [];
        IdleTimeout ??= from?.IdleTimeout ?? TimeSpan.FromMinutes(10);
        ConnectTimeout ??= from?.ConnectTimeout ?? TimeSpan.FromSeconds(5);
        HalfClose ??= from?.HalfClose ?? false;
        SendPreface ??= from?.SendPreface ?? false;
        TryNext ??= from?.TryNext ?? true;
        MaxTries ??= from?.MaxTries ?? 0;
        TriesTimeout ??= from?.TriesTimeout ?? TimeSpan.Zero;
        ServerTls ??= from?.ServerTls ?? false;
        ServerTlsName ??= from?.ServerTlsName;
        _certificate ??= from?._certificate;
        _key ??= from?._key;
        _passwords ??= from?._passwords;
        _authorities ??= from?._authorities;
        _verify ??= from?._verify ?? true;
        _depth ??= from?._depth ?? 5;
        _protocols ??= from?._protocols ?? TlsSettings.DefaultProtocols;
        _resume ??= from?._resume ?? true;
        if (_logs is null && !_logOff && from is not null)
        {
            _logs = from._logs;
            _logOff = from._logOff;
        }
    }

    /// <summary>Logs every session unless the configuration says something else.</summary>
    public void UseDefaultLog(string path, StreamVariables variables, ConfigLocation location)
    {
        if (_logs is null && !_logOff)
        {
            StreamTemplate format = StreamTemplate.Compile(DefaultFormat, variables, location, out _)!;
            _logs = [new StreamLogSpec(new LogTarget(path, null, LogOverflow.Drop, null), format, LogEscaping.Text, null)];
        }
    }

    public TlsClientSettings TlsClient => new()
    {
        Protocols = _protocols!.Value,
        Verify = _verify!.Value,
        AuthorityFile = _authorities,
        VerificationDepth = _depth,
        AllowResume = _resume!.Value,
        CertificateFile = _certificate,
        KeyFile = _key,
        PasswordFile = _passwords,
        IsHttp = false,
    };

    private static StreamSettings Of(DirectiveContext c) => c.Scope.Get<StreamSettings>();

    private static TimeSpan Timeout(DirectiveContext c)
    {
        TimeSpan time = c.Time(0);
        if (time <= TimeSpan.Zero)
        {
            c.Error(0, $"\"{c.Directive.Name}\" must be more than zero");
        }

        return time;
    }

    private static void AddListen(DirectiveContext c)
    {
        if (c.Directive.Args.Any(a => a.Value == "udp"))
        {
            c.Error("UDP is not supported yet");
        }
        else if (HttpCoreSettings.ReadListen(c) is { } listen)
        {
            if (listen.IsDefault)
            {
                c.Error("an address in a \"stream\" block belongs to one server, so \"default_server\" means nothing");
            }

            if (ConfigValue.TryParseDigits(c.Arg(0), out _) || c.Arg(0).Contains(':', StringComparison.Ordinal))
            {
                Of(c).Listens.Add(listen);
            }
            else
            {
                c.Error(0, "\"listen\" needs a port in a \"stream\" block");
            }
        }
    }

    private static void SetPass(DirectiveContext c)
    {
        StreamSettings settings = Of(c);
        string text = c.Arg(0);
        settings.Pass = c.Directive;
        if (!text.Contains('$', StringComparison.Ordinal))
        {
            if (ProxyTarget.ParseServer(text, isSecure: false) is null)
            {
                c.Error(0, $"\"{text}\" is not an address such as \"host:port\"");
            }

            return;
        }

        settings.DynamicTarget = StreamTemplate.Compile(c, 0);
        if (settings.DynamicTarget?.Names.FirstOrDefault(StreamVariables.IsFromClient) is { } name)
        {
            c.Warn($"\"proxy_pass {text}\" lets clients choose which server they reach with \"${name}\", also inside your network; use a \"map\" with the names you allow");
        }
    }

    private static void SetAlpn(DirectiveContext c)
    {
        string[] names = [.. c.Directive.Args.Select(a => a.Value)];
        if (Array.Exists(names, n => n.Length == 0 || Encoding.UTF8.GetByteCount(n) > 255))
        {
            c.Error("the name of a protocol must have 1 to 255 bytes");
        }

        Of(c).Alpn = names;
    }

    private static void AddLimit(DirectiveContext c)
    {
        var limit = new StreamLimit { Max = c.Number(1, 1, 65535) };
        Of(c).Limits.Add(limit);
        StreamZones.Of(c.Scope).Refer(c.Arg(0), c.Directive.Location, limit);
    }

    private static void AddFormat(DirectiveContext c)
    {
        if (LogDirectives.ReadFormat(c, out LogEscaping escaping) is not { } text)
        {
            return;
        }

        StreamTemplate? format = StreamTemplate.Compile(text, StreamVariables.Of(c.Scope), c.Directive.Location, out string? error);
        if (format is null || !format.FitsLog)
        {
            c.Error(error ?? "the log format is too long");
        }
        else if (!Of(c)._formats.TryAdd(c.Arg(0), (format, escaping)))
        {
            c.Error(0, $"log format \"{c.Arg(0)}\" already exists");
        }
    }

    private static void AddLog(DirectiveContext c)
    {
        StreamSettings settings = Of(c);
        if (LogDirectives.IsOff(c, settings._logs is not null, ref settings._logOff) || LogDirectives.ReadTarget(c) is not { } target)
        {
            return;
        }

        (StreamTemplate Format, LogEscaping Escaping) found = default;
        if (target.Format is null)
        {
            found.Format = StreamTemplate.Compile(DefaultFormat, StreamVariables.Of(c.Scope), c.Directive.Location, out _)!;
        }
        else
        {
            for (ConfigScope? scope = c.Scope; scope is not null && found.Format is null; scope = scope.Outer)
            {
                scope.Get<StreamSettings>()._formats.TryGetValue(target.Format, out found);
            }
        }

        if (found.Format is null)
        {
            c.Error($"unknown log format \"{target.Format}\"; \"log_format\" must come before it is used");
            return;
        }

        StreamTemplate? condition = null;
        if (target.Condition is not null)
        {
            condition = StreamTemplate.Compile(target.Condition, StreamVariables.Of(c.Scope), c.Directive.Location, out string? error);
            if (error is not null)
            {
                c.Error(error);
            }
        }

        (settings._logs ??= []).Add(new StreamLogSpec(target, found.Format, found.Escaping, condition));
    }
}

/// <summary>The key of <c>hash</c> in an <c>upstream</c>.</summary>
internal sealed class StreamHash : IConfigSettings
{
    public StreamTemplate? Key { get; private set; }

    public static void Set(DirectiveContext c)
    {
        bool isConsistent = c.ArgCount == 2;
        if (isConsistent && c.Arg(1) != "consistent")
        {
            c.Error(1, $"invalid parameter \"{c.Arg(1)}\"");
        }

        UpstreamConfig.SetMethod(c, isConsistent ? BalancingMethod.ConsistentHash : BalancingMethod.Hash);
        c.Scope.Get<StreamHash>().Key = StreamTemplate.Compile(c, 0);
    }

    public void InheritFrom(IConfigSettings? outer)
    {
    }
}

/// <summary>One <c>limit_conn</c>.</summary>
internal sealed class StreamLimit
{
    public StreamZone Zone { get; set; } = null!;

    public long Max { get; init; }
}

/// <summary>One <c>limit_conn_zone</c>. It gets its memory when the configuration goes live.</summary>
internal sealed class StreamZone(ZoneId id, StreamTemplate key) : IDisposable
{
    private ZoneRegistry? _registry;
    private LimitZone? _zone;

    public string Name => id.Name;

    public LimitZone Zone => _zone ?? throw new InvalidOperationException("The configuration is not active.");

    /// <summary>What a session is counted by. Empty means that it is not limited, and null that the value is too long.</summary>
    public byte[]? KeyOf(StreamSession session) => key.Evaluate(session);

    public void Activate(HttpServices services)
    {
        _zone = services.Zones.Acquire(id) ?? throw new ResourceException($"there is no room in the memory budget for zone \"{Name}\"");
        _registry = services.Zones;
    }

    public void Dispose()
    {
        _registry?.Release(id);
        _registry = null;
    }
}

/// <summary>The zones of the <c>stream</c> block, and who refers to them.</summary>
internal sealed class StreamZones : IConfigSettings
{
    private readonly Dictionary<string, StreamZone> _zones = [];
    private readonly List<(string Name, ConfigLocation Location, StreamLimit Limit)> _references = [];

    public IReadOnlyCollection<StreamZone> All => _zones.Values;

    public static StreamZones Of(ConfigScope scope) => (scope.Context == "stream" ? scope : scope.Outer!).Get<StreamZones>();

    public static void Add(DirectiveContext c)
    {
        StreamTemplate? key = StreamTemplate.Compile(c, 0);
        string[] zone = c.Arg(1).Split(':');
        if (zone is not [['z', 'o', 'n', 'e', '=', _, ..], _] || !ConfigValue.TryParseSize(zone[1], out long bytes))
        {
            c.Error(1, $"invalid zone \"{c.Arg(1)}\"; an example is \"zone=name:10m\"");
        }
        else if (bytes is < LimitZone.MinBytes or > 1L << 33)
        {
            c.Error(1, "a zone needs at least 32k and at most 8g");
        }
        else if (key is not null)
        {
            // The counters of a "http" block with the same name have nothing to do with these.
            string name = zone[0][5..];
            var id = new ZoneId(ZoneKind.Concurrency, "stream:" + name, bytes, c.Arg(0));
            if (!Of(c.Scope)._zones.TryAdd(name, new StreamZone(id, key)))
            {
                c.Error(1, $"zone \"{name}\" is defined twice");
            }
        }
    }

    public void Refer(string name, ConfigLocation location, StreamLimit limit) => _references.Add((name, location, limit));

    public void InheritFrom(IConfigSettings? outer)
    {
    }

    /// <summary>Connects every <c>limit_conn</c> with its zone.</summary>
    public void Check(List<ConfigProblem> errors)
    {
        foreach ((string name, ConfigLocation location, StreamLimit limit) in _references)
        {
            if (_zones.TryGetValue(name, out StreamZone? zone))
            {
                limit.Zone = zone;
            }
            else
            {
                errors.Add(new ConfigProblem(location, $"there is no limit_conn_zone with the name \"{name}\" in the \"stream\" block"));
            }
        }
    }
}
