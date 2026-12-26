using System.Net;
using System.Net.Sockets;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Logging;
using NETWebServer.Net.Tls;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http;

/// <summary>What the Server response header says.</summary>
public enum ServerTokens
{
    /// <summary>The header is left out.</summary>
    None,

    /// <summary>The name without a version.</summary>
    Off,

    /// <summary>The name and version.</summary>
    On,
}

/// <summary>An <c>access_log</c> before its file is opened. The path can be a <see cref="SyslogAddress"/>.</summary>
public sealed record AccessLogSpec(string Path, LogFormat Format, LogOverflow Overflow, ValueTemplate? Condition = null);

/// <summary>One <c>listen</c> directive.</summary>
public sealed record ListenSpec(IPEndPoint Address, bool IsDefault, bool Ssl, int? Backlog, ConfigLocation Location, bool ProxyProtocol = false, bool Quic = false);

/// <summary>Settings of the core HTTP directives.</summary>
public sealed class HttpCoreSettings : IConfigSettings
{
    private static readonly string[] All = ["http", "server", "location"];
    private static readonly string[] HttpAndServer = ["http", "server"];

    private readonly Dictionary<string, LogFormat> _formats = [];
    private List<AccessLogSpec>? _accessLogs;
    private bool _accessLogOff;

    public static IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new("http", [ConfigBinder.Main], 0, 0, _ => { }) { Opens = "http" },
        new("server", ["http"], 0, 0, _ => { }) { Opens = "server", Repeatable = true },
        new("location", ["server", "location"], 1, 2, SetLocation) { Opens = "location", Repeatable = true },
        new("listen", ["server"], 1, 8, SetListen) { Repeatable = true },
        new("server_name", ["server"], 1, 100, SetServerName) { Repeatable = true },
        new("connections_per_client", ["http"], 1, 1, c => Of(c).ConnectionsPerClient = (int)c.Number(0, 0, 1_000_000)),
        new("client_header_timeout", HttpAndServer, 1, 1, c => Of(c).HeaderTimeout = c.Time(0)),
        new("client_body_timeout", All, 1, 1, c => Of(c).BodyTimeout = c.Time(0)),
        new("send_timeout", All, 1, 1, c => Of(c).SendTimeout = c.Time(0)),
        new("keepalive_timeout", HttpAndServer, 1, 1, c => Of(c).KeepAliveTimeout = c.Time(0)),
        new("keepalive_requests", HttpAndServer, 1, 1, c => Of(c).KeepAliveRequests = (int)c.Number(0, 1, int.MaxValue)),
        new("client_max_body_size", All, 1, 1, c => Of(c).MaxBodyBytes = c.Size(0)),
        new("http2", HttpAndServer, 1, 1, c => Of(c).Http2 = c.Flag(0)),
        new("http2_max_concurrent_streams", HttpAndServer, 1, 1, c => Of(c).Http2MaxStreams = (int)c.Number(0, 1, 1000)),
        new("http3", HttpAndServer, 1, 1, c => Of(c).Http3 = c.Flag(0)),
        new("http3_max_concurrent_streams", HttpAndServer, 1, 1, c => Of(c).Http3MaxStreams = (int)c.Number(0, 1, 1000)),
        new("http3_advertise", HttpAndServer, 1, 1, c => Of(c).Http3Advertise = c.Flag(0)),
        new("large_client_header_buffers", HttpAndServer, 2, 2, SetHeaderBuffers),
        new("max_headers", HttpAndServer, 1, 1, c => Of(c).MaxHeaders = (int)c.Number(0, 1, 1000)),
        new("server_tokens", All, 1, 1, SetServerTokens),
        new("default_type", All, 1, 1, SetDefaultType),
        new("log_format", ["http"], 2, 64, SetLogFormat) { Repeatable = true },
        new("internal", ["location"], 0, 0, c => Of(c).IsInternal = true),
        new("satisfy", All, 1, 1, SetSatisfy),
        new("error_page", All, 2, 64, SetErrorPage) { Repeatable = true },
        new("access_log", All, 1, 4, SetAccessLog) { Repeatable = true },
        DirectiveSpec.NotNeeded("sendfile", All, flag: true),
        DirectiveSpec.NotNeeded("sendfile_max_chunk", All),
        DirectiveSpec.NotNeeded("tcp_nopush", All, flag: true),
        DirectiveSpec.NotNeeded("tcp_nodelay", All, flag: true),
        DirectiveSpec.NotNeeded("types_hash_max_size", All),
        DirectiveSpec.NotNeeded("types_hash_bucket_size", All),
        DirectiveSpec.NotNeeded("server_names_hash_max_size", ["http"]),
        DirectiveSpec.NotNeeded("server_names_hash_bucket_size", ["http"]),
        DirectiveSpec.NotNeeded("variables_hash_max_size", ["http"]),
        DirectiveSpec.NotNeeded("variables_hash_bucket_size", ["http"]),
        .. TlsSettings.DirectivesFor(HttpAndServer),
        .. RealIpSettings.Directives,
    ];

    public List<ListenSpec> Listens { get; } = [];

    public List<HostName> ServerNames { get; } = [];

    /// <summary>The location's modifier: empty, <c>=</c>, <c>^~</c>, <c>~</c>, <c>~*</c>, or <c>@</c> for a named location.</summary>
    public string LocationModifier { get; private set; } = "";

    public ByteRegex? LocationRegex { get; private set; }

    public int[] LocationRegexSlots { get; private set; } = [];

    /// <summary>Whether the location is only for internal redirects.</summary>
    public bool IsInternal { get; private set; }

    internal List<ErrorPageRule> ErrorPages { get; private set; } = [];

    public string LocationPath { get; private set; } = "";

    public int? ConnectionsPerClient { get; private set; }

    public TimeSpan? HeaderTimeout { get; private set; }

    public TimeSpan? BodyTimeout { get; private set; }

    public TimeSpan? SendTimeout { get; private set; }

    public TimeSpan? KeepAliveTimeout { get; private set; }

    public int? KeepAliveRequests { get; private set; }

    /// <summary>Whether one rule is enough, or all of them must allow a request.</summary>
    public bool? SatisfyAny { get; private set; }

    public bool? Http2 { get; private set; }

    public int? Http2MaxStreams { get; private set; }

    public bool? Http3 { get; private set; }

    public int? Http3MaxStreams { get; private set; }

    /// <summary>Whether responses over TCP tell clients that they can use HTTP/3.</summary>
    public bool? Http3Advertise { get; private set; }

    /// <summary>Zero means no limit, as in nginx.</summary>
    public long? MaxBodyBytes { get; private set; }

    public int? MaxHeadBytes { get; private set; }

    public int? MaxHeaders { get; private set; }

    public ServerTokens? ServerTokens { get; private set; }

    public byte[]? DefaultType { get; private set; }

    public IReadOnlyList<AccessLogSpec> AccessLogs => _accessLogOff ? [] : _accessLogs ?? [];

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (HttpCoreSettings?)outer;
        ConnectionsPerClient ??= from?.ConnectionsPerClient ?? 256;
        HeaderTimeout ??= from?.HeaderTimeout ?? TimeSpan.FromSeconds(15);
        BodyTimeout ??= from?.BodyTimeout ?? TimeSpan.FromSeconds(30);
        SendTimeout ??= from?.SendTimeout ?? TimeSpan.FromSeconds(30);
        KeepAliveTimeout ??= from?.KeepAliveTimeout ?? TimeSpan.FromSeconds(75);
        KeepAliveRequests ??= from?.KeepAliveRequests ?? 1000;
        SatisfyAny ??= from?.SatisfyAny ?? false;
        Http2 ??= from?.Http2 ?? false;
        Http2MaxStreams ??= from?.Http2MaxStreams ?? 128;
        Http3 ??= from?.Http3 ?? true;
        Http3MaxStreams ??= from?.Http3MaxStreams ?? 128;
        Http3Advertise ??= from?.Http3Advertise ?? true;
        MaxBodyBytes ??= from?.MaxBodyBytes ?? 1024 * 1024;
        MaxHeadBytes ??= from?.MaxHeadBytes ?? Http1RequestParser.MaxHeadBytes;
        MaxHeaders ??= from?.MaxHeaders ?? 100;
        ServerTokens ??= from?.ServerTokens ?? Http.ServerTokens.Off;
        DefaultType ??= from?.DefaultType ?? "text/plain"u8.ToArray();
        if (ErrorPages.Count == 0 && from is not null)
        {
            ErrorPages = from.ErrorPages;
        }

        if (_accessLogs is null && !_accessLogOff && from is not null)
        {
            _accessLogs = from._accessLogs;
            _accessLogOff = from._accessLogOff;
        }
    }

    /// <summary>Turns on nginx's default access log, for a <c>http</c> block that says nothing about logs.</summary>
    internal void UseDefaultAccessLog(string path)
    {
        if (_accessLogs is null && !_accessLogOff)
        {
            _accessLogs = [new AccessLogSpec(path, LogFormat.Compile(LogFormat.Combined, LogEscaping.Text, out _)!, LogOverflow.Drop)];
        }
    }

    private static HttpCoreSettings Of(DirectiveContext c) => c.Scope.Get<HttpCoreSettings>();

    private static void SetSatisfy(DirectiveContext c)
    {
        if (c.Arg(0) is not ("all" or "any"))
        {
            c.Error(0, "\"satisfy\" must be \"all\" or \"any\"");
        }

        Of(c).SatisfyAny = c.Arg(0) == "any";
    }

    private static void SetLocation(DirectiveContext c)
    {
        HttpCoreSettings settings = Of(c);
        string path = c.Arg(c.ArgCount - 1);
        settings.LocationPath = path;
        if (c.ArgCount == 2)
        {
            settings.LocationModifier = c.Arg(0);
            if (settings.LocationModifier is "~" or "~*")
            {
                // On Windows files are found with any case, so a rule about them must ignore case too.
                bool ignoreCase = settings.LocationModifier == "~*" || OperatingSystem.IsWindows();
                settings.LocationRegex = ByteRegex.Create(path, ignoreCase, out string? error);
                if (settings.LocationRegex is null)
                {
                    c.Error(1, error!);
                    return;
                }

                WarnIfSlow(c, settings.LocationRegex);
                settings.LocationRegexSlots = HttpVariables.Of(c.Scope).DeclareGroups(settings.LocationRegex, c.Error);
                return;
            }

            if (settings.LocationModifier is not ("=" or "^~"))
            {
                c.Error(0, $"unknown location modifier \"{settings.LocationModifier}\"");
                return;
            }
        }

        if (c.ArgCount == 1 && path.StartsWith('@') && path.Length > 1)
        {
            settings.LocationModifier = "@";
            return;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(path);
        if (!path.StartsWith('/'))
        {
            c.Error($"location \"{path}\" must start with a slash");
        }
        else if (!path.Contains('%', StringComparison.Ordinal)
            && (!PathNormalizer.TryNormalize(bytes, new byte[bytes.Length], out int length) || length != bytes.Length))
        {
            // Such a location could never match, because requests are normalised first.
            c.Error($"location \"{path}\" contains a dot segment or repeated slash and would never match");
        }
    }

    private static void SetListen(DirectiveContext c)
    {
        if (ReadListen(c, allowQuic: true) is { } listen)
        {
            Of(c).Listens.Add(listen);
        }
    }

    /// <summary>Reads a <c>listen</c> line. Returns null after an error.</summary>
    internal static ListenSpec? ReadListen(DirectiveContext c, bool allowQuic = false)
    {
        if (!TryParseAddress(c.Arg(0), out IPEndPoint? address))
        {
            c.Error(0, $"invalid address \"{c.Arg(0)}\" in \"listen\"; use a port, an IP address with a port, or [IPv6]:port");
            return null;
        }

        bool isDefault = false;
        bool ssl = false;
        bool proxyProtocol = false;
        bool quic = false;
        int? backlog = null;
        for (int i = 1; i < c.ArgCount; i++)
        {
            string option = c.Arg(i);
            if (option is "default_server")
            {
                isDefault = true;
            }
            else if (option is "ssl")
            {
                ssl = true;
            }
            else if (option is "proxy_protocol")
            {
                proxyProtocol = true;
            }
            else if (option is "reuseport")
            {
                c.Warn("\"reuseport\" is not needed; the server spreads connections over several sockets by itself");
            }
            else if (option is "quic" && allowQuic)
            {
                quic = true;
            }
            else if (option.StartsWith("backlog=", StringComparison.Ordinal)
                && ConfigValue.TryParseDigits(option.AsSpan(8), out long value) && value is > 0 and <= 1_000_000)
            {
                backlog = (int)value;
            }
            else
            {
                c.Error(i, option is "http2" ? "HTTP/2 is turned on with \"http2 on;\" in the server block" : $"invalid \"listen\" parameter \"{option}\"");
                return null;
            }
        }

        if (quic && (ssl || proxyProtocol))
        {
            c.Error($"\"quic\" cannot be combined with \"{(ssl ? "ssl" : "proxy_protocol")}\"; QUIC always uses TLS, and clients must connect directly");
            return null;
        }

        if (quic && !QuicServer.IsSupported)
        {
            c.Error(OperatingSystem.IsWindows()
                ? "HTTP/3 needs Windows 11 or Windows Server 2022, or later"
                : "HTTP/3 needs the library libmsquic, which is not installed; see docs/http3.md");
            return null;
        }

        return new ListenSpec(address!, isDefault, ssl, backlog, c.Directive.Location, proxyProtocol, quic);
    }

    internal static bool TryParseAddress(string text, out IPEndPoint? address)
    {
        address = null;
        if (ConfigValue.TryParseDigits(text, out long port))
        {
            address = port <= 65535 ? new IPEndPoint(IPAddress.Any, (int)port) : null;
            return address is not null;
        }

        int colon = text.LastIndexOf(':');
        string host = text;
        port = 80;
        if (colon >= 0 && !text.EndsWith(']'))
        {
            if (!ConfigValue.TryParseDigits(text.AsSpan(colon + 1), out port) || port > 65535)
            {
                return false;
            }

            host = text[..colon];
        }

        IPAddress? ip;
        if (host == "*")
        {
            ip = IPAddress.Any;
        }
        else if (host == "localhost")
        {
            ip = IPAddress.Loopback;
        }
        else if (host.StartsWith('[') && host.EndsWith(']'))
        {
            if (!IPAddress.TryParse(host[1..^1], out ip) || ip.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return false;
            }
        }
        else if (host.Count(ch => ch == '.') != 3 || !IPAddress.TryParse(host, out ip) || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            // Four parts are required: .NET would read "10.1" as 10.0.0.1.
            return false;
        }

        address = new IPEndPoint(ip, (int)port);
        return true;
    }

    /// <summary>Warns about a pattern whose running time the client could stretch.</summary>
    public static void WarnIfSlow(DirectiveContext c, ByteRegex regex)
    {
        ArgumentNullException.ThrowIfNull(c);
        ArgumentNullException.ThrowIfNull(regex);
        if (regex.Backtracks)
        {
            c.Warn($"the pattern \"{regex.Pattern}\" uses lookaround, backreferences or atomic groups, so it is slower and stops after 100 ms");
        }
    }

    private static void SetServerName(DirectiveContext c)
    {
        for (int i = 0; i < c.ArgCount; i++)
        {
            HostName? name = HostName.Parse(c.Arg(i), out string? error);
            if (name is null)
            {
                c.Error(i, error!);
                continue;
            }

            if (name.Regex is not null)
            {
                WarnIfSlow(c, name.Regex);
                name.Slots = HttpVariables.Of(c.Scope).DeclareGroups(name.Regex, c.Error);
            }

            Of(c).ServerNames.Add(name);
        }
    }

    private static void SetErrorPage(DirectiveContext c)
    {
        ValueTemplate? target = ValueTemplate.Compile(c, c.ArgCount - 1);
        int last = c.ArgCount - 1;
        int? answer = null;
        if (c.Arg(last - 1).StartsWith('='))
        {
            string text = c.Arg(--last);
            if (text.Length == 1)
            {
                answer = 0;
            }
            else if (ConfigValue.TryParseDigits(text.AsSpan(1), out long value) && value is >= 200 and <= 599)
            {
                answer = (int)value;
            }
            else
            {
                c.Error(last, $"invalid status \"{text}\"");
                return;
            }
        }

        if (last == 0)
        {
            c.Error("\"error_page\" needs at least one status");
        }

        if (target is null)
        {
            return;
        }

        if (target.Prefix.IsEmpty || !(target.Prefix[0] is (byte)'/' or (byte)'@' || IsUrl(target.Prefix)))
        {
            c.Error(c.ArgCount - 1, "the page must start with \"/\", \"@\", \"http://\" or \"https://\"");
            return;
        }

        for (int i = 0; i < last; i++)
        {
            Of(c).ErrorPages.Add(new ErrorPageRule((int)c.Number(i, 400, 599), target, answer));
        }
    }

    internal static bool IsUrl(ReadOnlySpan<byte> text) => text.StartsWith("http://"u8) || text.StartsWith("https://"u8);

    private static void SetHeaderBuffers(DirectiveContext c)
    {
        long count = c.Number(0, 1, 64);
        long size = c.Size(1, 1024, Http1RequestParser.MaxHeadBytes);
        if (count * size > Http1RequestParser.MaxHeadBytes)
        {
            c.Error($"request headers are limited to {Http1RequestParser.MaxHeadBytes / 1024}k in total");
            return;
        }

        Of(c).MaxHeadBytes = (int)(count * size);
    }

    private static void SetServerTokens(DirectiveContext c)
    {
        ServerTokens? value = c.Arg(0) switch
        {
            "on" => Http.ServerTokens.On,
            "off" => Http.ServerTokens.Off,
            "none" => Http.ServerTokens.None,
            _ => null,
        };
        if (value is null)
        {
            c.Error(0, "\"server_tokens\" must be \"on\", \"off\" or \"none\"");
        }

        Of(c).ServerTokens = value;
    }

    private static void SetDefaultType(DirectiveContext c)
    {
        byte[] type = Encoding.UTF8.GetBytes(c.Arg(0));
        if (type.Length > 256 || !HttpSyntax.IsFieldValue(type))
        {
            c.Error(0, "the type is too long or contains characters that are not allowed");
        }

        Of(c).DefaultType = type;
    }

    private static void SetLogFormat(DirectiveContext c)
    {
        if (LogDirectives.ReadFormat(c, out LogEscaping escaping) is not { } text)
        {
            return;
        }

        LogFormat? format = LogFormat.Compile(text, escaping, out string? error,
            variable => HttpVariables.Of(c.Scope).Reference(variable, c.Directive.Location, out _));
        if (format is null)
        {
            c.Error(error!);
        }
        else if (c.Arg(0) == "combined" || !Of(c)._formats.TryAdd(c.Arg(0), format))
        {
            c.Error(0, $"log format \"{c.Arg(0)}\" already exists");
        }
    }

    private static void SetAccessLog(DirectiveContext c)
    {
        HttpCoreSettings settings = Of(c);
        if (LogDirectives.IsOff(c, settings._accessLogs is not null, ref settings._accessLogOff) || LogDirectives.ReadTarget(c) is not { } target)
        {
            return;
        }

        LogFormat? format = null;
        if (target.Format is null or "combined")
        {
            format = LogFormat.Compile(LogFormat.Combined, LogEscaping.Text, out _);
        }
        else
        {
            for (ConfigScope? scope = c.Scope; scope is not null && format is null; scope = scope.Outer)
            {
                scope.Get<HttpCoreSettings>()._formats.TryGetValue(target.Format, out format);
            }
        }

        if (format is null)
        {
            c.Error($"unknown log format \"{target.Format}\"; \"log_format\" must come before it is used");
            return;
        }

        ValueTemplate? condition = target.Condition is null ? null : ValueTemplate.Compile(target.Condition, c, 0);
        (settings._accessLogs ??= []).Add(new AccessLogSpec(target.Path, format, target.Overflow, condition));
    }
}
