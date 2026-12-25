using System.Security.Authentication;
using System.Text;
using NETWebServer.Cache;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Net.Tls;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Proxy;

/// <summary>The <c>proxy_*</c> directives of one block, and those that the other protocols share with them.</summary>
internal partial class ProxyConfig : IConfigSettings
{
    private const int MaxReadAheadBuffers = 1024;

    protected static readonly string[] All = ["http", "server", "location"];

    private static readonly Dictionary<string, NextUpstream> NextNames = new()
    {
        ["error"] = NextUpstream.Error,
        ["timeout"] = NextUpstream.Timeout,
        ["invalid_header"] = NextUpstream.InvalidHeader,
        ["http_500"] = NextUpstream.Http500,
        ["http_502"] = NextUpstream.Http502,
        ["http_503"] = NextUpstream.Http503,
        ["http_504"] = NextUpstream.Http504,
        ["http_403"] = NextUpstream.Http403,
        ["http_404"] = NextUpstream.Http404,
        ["http_429"] = NextUpstream.Http429,
        ["non_idempotent"] = NextUpstream.NonIdempotent,
        ["off"] = NextUpstream.None,
    };

    // Only for this block.
    private ConfigDirective? _pass;
    private string _target = "";
    private ValueTemplate? _dynamicTarget;

    // Lists replace those of the outer block as a whole, as in nginx.
    private List<SentHeader> _headers = [];
    private List<byte[]> _hidden = [];
    private List<byte[]> _passed = [];
    private List<RedirectRule?> _redirects = [];
    private bool _noRedirect;

    private byte[]? _method;
    private ValueTemplate? _body;
    private bool? _passHeaders;
    private bool? _passBody;
    private bool? _allowUnderscores;
    private AccelHeaders? _ignored;
    private bool? _intercept;
    private bool? _buffering;
    private int? _buffers;
    private int? _headBytes;
    private bool? _requestBuffering;
    private string? _bodyFolder;
    private bool? _ignoreAbort;
    private TimeSpan? _connectTimeout;
    private TimeSpan? _sendTimeout;
    private TimeSpan? _readTimeout;
    private NextUpstream? _next;
    private int? _tries;
    private TimeSpan? _triesTimeout;

    private string? _certificate;
    private string? _key;
    private string? _passwords;
    private string? _authorities;
    private bool? _verify;
    private int? _depth;
    private ValueTemplate? _tlsName;
    private SslProtocols? _protocols;
    private bool? _resume;
    private bool? _http2;

    public static IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        .. Common("proxy_"),
        .. Headers("proxy_"),
        .. Passing("proxy_"),
        .. Tls("proxy_"),
        new("proxy_method", All, 1, 1, SetMethod),
        new("proxy_set_body", All, 1, 1, c => Of(c)._body = ValueTemplate.Compile(c, 0)),
        new("underscores_in_headers", ["http", "server"], 1, 1, c => Of(c)._allowUnderscores = c.Flag(0)),
        new("proxy_redirect", All, 1, 2, AddRedirect) { Repeatable = true },
        new("client_body_temp_path", All, 1, 1, c => Of(c)._bodyFolder = c.Document.ResolvePath(c.Arg(0))),
        new("proxy_http_version", All, 1, 1, SetVersion),
        new("proxy_cache_convert_head", All, 1, 1, c => Of(c)._cacheConvertHead = c.Flag(0)),
    ];

    /// <summary>What every protocol has.</summary>
    protected static IEnumerable<DirectiveSpec> Common(string prefix) =>
    [
        new(prefix + "pass", ["location"], 1, 1, c => Of(c).SetPass(c)),
        new(prefix + "buffer_size", All, 1, 1, SetBufferSize),
        new(prefix + "connect_timeout", All, 1, 1, c => Of(c)._connectTimeout = Timeout(c)),
        new(prefix + "send_timeout", All, 1, 1, c => Of(c)._sendTimeout = Timeout(c)),
        new(prefix + "read_timeout", All, 1, 1, c => Of(c)._readTimeout = Timeout(c)),
        new(prefix + "next_upstream", All, 1, 16, SetNext),
        new(prefix + "next_upstream_tries", All, 1, 1, c => Of(c)._tries = (int)c.Number(0, 0, 1000)),
        new(prefix + "next_upstream_timeout", All, 1, 1, c => Of(c)._triesTimeout = c.Time(0)),
        new(prefix + "ignore_client_abort", All, 1, 1, c => Of(c)._ignoreAbort = c.Flag(0)),
    ];

    /// <summary>For protocols with the headers of HTTP in both directions.</summary>
    protected static IEnumerable<DirectiveSpec> Headers(string prefix) =>
        [new(prefix + "set_header", All, 2, 2, AddHeader) { Repeatable = true }];

    /// <summary>For protocols whose responses have the headers of HTTP.</summary>
    protected static IEnumerable<DirectiveSpec> Answers(string prefix) =>
    [
        new(prefix + "hide_header", All, 1, 1, c => AddName(c, Of(c)._hidden)) { Repeatable = true },
        new(prefix + "pass_header", All, 1, 1, AddPassed) { Repeatable = true },
        new(prefix + "ignore_headers", All, 1, 16, SetIgnored),
        new(prefix + "intercept_errors", All, 1, 1, c => Of(c)._intercept = c.Flag(0)),
    ];

    /// <summary>For protocols that carry whole requests and responses, one after the other.</summary>
    protected static IEnumerable<DirectiveSpec> Passing(string prefix) =>
    [
        .. Answers(prefix),
        new(prefix + "pass_request_headers", All, 1, 1, c => Of(c)._passHeaders = c.Flag(0)),
        new(prefix + "pass_request_body", All, 1, 1, c => Of(c)._passBody = c.Flag(0)),
        new(prefix + "buffering", All, 1, 1, c => Of(c)._buffering = c.Flag(0)),
        new(prefix + "buffers", All, 2, 2, SetBuffers),
        new(prefix + "request_buffering", All, 1, 1, c => Of(c)._requestBuffering = c.Flag(0)),
        .. Caching(prefix),
    ];

    /// <summary>For protocols that can run over TLS.</summary>
    protected static IEnumerable<DirectiveSpec> Tls(string prefix) =>
    [
        new(prefix + "ssl_certificate", All, 1, 1, c => Of(c)._certificate = TlsSettings.CertificatePath(c)),
        new(prefix + "ssl_certificate_key", All, 1, 1, c => Of(c)._key = TlsSettings.KeyPath(c)),
        new(prefix + "ssl_password_file", All, 1, 1, c => Of(c)._passwords = TlsSettings.PasswordPath(c)),
        new(prefix + "ssl_trusted_certificate", All, 1, 1, c => Of(c)._authorities = c.Document.ResolveConfigPath(c.Arg(0))),
        new(prefix + "ssl_verify", All, 1, 1, c => Of(c)._verify = ReadVerify(c)),
        new(prefix + "ssl_verify_depth", All, 1, 1, c => Of(c)._depth = (int)c.Number(0, 0, 10)),
        new(prefix + "ssl_name", All, 1, 1, c => Of(c)._tlsName = ValueTemplate.Compile(c, 0)),
        new(prefix + "ssl_server_name", All, 1, 1, CheckServerName),
        new(prefix + "ssl_protocols", All, 1, 6, c => Of(c)._protocols = TlsSettings.ReadProtocols(c)),
        new(prefix + "ssl_session_reuse", All, 1, 1, c => Of(c)._resume = c.Flag(0)),
    ];

    protected virtual string AddressExample => "http://host:port";

    /// <summary>Whether to buffer both directions if nothing is said about it.</summary>
    protected virtual bool BuffersByDefault => false;

    /// <summary>The directive that chooses the server, if this block has it.</summary>
    public ConfigDirective? Pass => _pass;

    /// <summary>What the location's handler uses, or null if nothing is passed on.</summary>
    public ProxySettings? Built { get; private set; }

    public void UseDefaultBodyFolder(string folder) => _bodyFolder ??= folder;

    public virtual void InheritFrom(IConfigSettings? outer)
    {
        var from = (ProxyConfig?)outer;
        _headers = _headers.Count > 0 || from is null ? _headers : from._headers;
        _hidden = _hidden.Count > 0 || from is null ? _hidden : from._hidden;
        _passed = _passed.Count > 0 || from is null ? _passed : from._passed;
        if (_redirects.Count == 0 && !_noRedirect)
        {
            _redirects = from?._redirects ?? [null];
            _noRedirect = from?._noRedirect ?? false;
        }

        _method ??= from?._method;
        _body ??= from?._body;
        _passHeaders ??= from?._passHeaders ?? true;
        _passBody ??= from?._passBody ?? true;
        _allowUnderscores ??= from?._allowUnderscores ?? false;
        _ignored ??= from?._ignored ?? AccelHeaders.None;
        _intercept ??= from?._intercept ?? false;
        _buffering ??= from?._buffering ?? BuffersByDefault;
        _buffers ??= from?._buffers ?? 8;
        _headBytes ??= from?._headBytes ?? BufferPool.MediumBytes;
        _requestBuffering ??= from?._requestBuffering ?? BuffersByDefault;
        _bodyFolder ??= from?._bodyFolder;
        _ignoreAbort ??= from?._ignoreAbort ?? false;
        _connectTimeout ??= from?._connectTimeout ?? TimeSpan.FromSeconds(5);
        _sendTimeout ??= from?._sendTimeout ?? TimeSpan.FromSeconds(60);
        _readTimeout ??= from?._readTimeout ?? TimeSpan.FromSeconds(60);
        _next ??= from?._next ?? (NextUpstream.Error | NextUpstream.Timeout);
        _tries ??= from?._tries ?? 0;
        _triesTimeout ??= from?._triesTimeout ?? TimeSpan.Zero;
        _certificate ??= from?._certificate;
        _key ??= from?._key;
        _passwords ??= from?._passwords;
        _authorities ??= from?._authorities;
        _verify ??= from?._verify ?? true;
        _depth ??= from?._depth ?? 5;
        _tlsName ??= from?._tlsName;
        _protocols ??= from?._protocols ?? TlsSettings.DefaultProtocols;
        _resume ??= from?._resume ?? true;
        _http2 ??= from?._http2 ?? IsGrpc;
        InheritCache(from);
    }

    /// <summary>Puts the settings of a location together, once every directive is known.</summary>
    public void Build(ConfigScope scope, UpstreamSet upstreams, CacheSet caches, List<ConfigProblem> errors)
    {
        if (_pass is null)
        {
            return;
        }

        HttpCoreSettings core = scope.Get<HttpCoreSettings>();
        ProxyConfig shared = scope.Get<ProxyConfig>();
        string folder = shared._bodyFolder!;
        AppSettings? app = BuildApp();
        ProxyTarget? target = _dynamicTarget is null ? ParseTarget(_target) : null;
        if (target is null && _dynamicTarget is null)
        {
            // Reported already.
            return;
        }

        if (app is not null && target is not null)
        {
            CheckServers(target, upstreams, errors);
        }

        if (target is { Uri: not "" } && (core.LocationRegex is not null || core.LocationModifier == "@"))
        {
            errors.Add(new ConfigProblem(_pass.Location, "\"proxy_pass\" cannot have a path in a location with a regular expression or a name, because it is not clear what the path would replace"));
        }

        TlsClient? tls = target?.IsSecure ?? MayBeSecure ? LoadTls(upstreams, _pass, errors) : null;

        if (_requestBuffering!.Value || app is not null)
        {
            upstreams.UseFolder(folder);
        }

        Built = new ProxySettings
        {
            Target = target,
            Servers = target is null ? null : upstreams.Find(target),
            DynamicTarget = _dynamicTarget,
            Upstreams = upstreams,
            Resolver = scope.Get<ResolverConfig>().Resolver,
            LocationLength = Encoding.UTF8.GetByteCount(core.LocationPath),
            Method = _method,
            Headers = [.. _headers.Where(h => Special(h) is null)],
            Host = Find("Host"),
            Upgrade = Find("Upgrade"),
            Connection = Find("Connection"),
            Body = _body,
            PassHeaders = _passHeaders!.Value,
            PassBody = _passBody!.Value,
            App = app,
            IsHttp2 = _http2!.Value,
            IsGrpc = IsGrpc,
            Cache = BuildCache(scope, caches, app is not null, errors),
            Caches = caches,
            AllowUnderscores = shared._allowUnderscores!.Value,
            HiddenHeaders = [.. _hidden],
            PassedHeaders = [.. _passed],
            Accel = (AccelHeaders.Redirect | AccelHeaders.Buffering) & ~_ignored!.Value,
            SavesHeaders = HttpVariables.Of(scope).UsesFamily(ProxyVariables.HeaderFamily),
            SavesTrailers = HttpVariables.Of(scope).UsesFamily(ProxyVariables.TrailerFamily),
            InterceptErrors = _intercept!.Value,
            Redirects = [.. _redirects.Select(r => r ?? (app is null ? DefaultRedirect(target, core) : null)).OfType<RedirectRule>()],
            BodyFolder = _requestBuffering!.Value ? folder : null,
            UnknownLengthFolder = app is null ? null : folder,
            IgnoresClientAbort = _ignoreAbort!.Value,
            ReadAheadBuffers = _buffering!.Value ? _buffers!.Value : 1,
            MaxHeadBytes = _headBytes!.Value,
            ConnectTimeoutMs = (long)_connectTimeout!.Value.TotalMilliseconds,
            SendTimeoutMs = (long)_sendTimeout!.Value.TotalMilliseconds,
            ReadTimeoutMs = (long)_readTimeout!.Value.TotalMilliseconds,
            Next = _next!.Value,
            MaxTries = _tries!.Value,
            TriesTimeoutMs = (long)_triesTimeout!.Value.TotalMilliseconds,
            Tls = tls,
            TlsName = _tlsName,
        };

        ValueTemplate? Find(string name) => _headers.Find(h => Special(h) == name)?.Value;
    }

    /// <summary>Loads what the <c>proxy_ssl_*</c> lines name. Reports an error and returns null if that fails.</summary>
    /// <param name="upstreams">Where clients with the same settings are shared.</param>
    /// <param name="line">The line to name in an error.</param>
    /// <param name="errors">Where errors go.</param>
    /// <param name="http2">Whether the servers speak HTTP/2. Null means as for requests.</param>
    public TlsClient? LoadTls(UpstreamSet upstreams, ConfigDirective line, List<ConfigProblem> errors, bool? http2 = null)
    {
        try
        {
            return upstreams.FindTls(new TlsClientSettings
            {
                Protocols = _protocols!.Value,
                Verify = _verify!.Value,
                AuthorityFile = _authorities,
                VerificationDepth = _depth,
                AllowResume = _resume!.Value,
                CertificateFile = _certificate,
                KeyFile = _key,
                PasswordFile = _passwords,
                Http2 = http2 ?? _http2!.Value,
            });
        }
        catch (TlsConfigurationException e)
        {
            errors.Add(new ConfigProblem(line.Location, e.Message));
            return null;
        }
    }

    /// <summary>The name of a header that is not simply sent, or null.</summary>
    private static string? Special(SentHeader header) => KnownHeaders.Find(header.Name) switch
    {
        KnownHeader.Host => "Host",
        KnownHeader.Upgrade => "Upgrade",
        KnownHeader.Connection => "Connection",
        KnownHeader.ContentLength or KnownHeader.TransferEncoding => "Framing",
        _ => null,
    };

    /// <summary>Changes the address of the other server into the location that leads to it.</summary>
    private static RedirectRule? DefaultRedirect(ProxyTarget? target, HttpCoreSettings core)
    {
        if (target is null || core.LocationRegex is not null || core.LocationModifier == "@")
        {
            return null;
        }

        string from = $"{(target.IsSecure ? "https" : "http")}://{target.Authority}{target.Uri}";
        return target.Uri.Length > 0
            ? new RedirectRule(null, [], ValueTemplate.Literal(from), ValueTemplate.Literal(core.LocationPath))
            : new RedirectRule(null, [], ValueTemplate.Literal(from + "/"), ValueTemplate.Literal("/"));
    }

    /// <summary>The settings that a directive belongs to. The start of its name says which protocol it is about.</summary>
    protected static ProxyConfig Of(DirectiveContext c) => c.Directive.Name[..Math.Max(c.Directive.Name.IndexOf('_', StringComparison.Ordinal), 0)] switch
    {
        "fastcgi" => c.Scope.Get<FastCgiConfig>(),
        "uwsgi" => c.Scope.Get<UwsgiConfig>(),
        "scgi" => c.Scope.Get<ScgiConfig>(),
        "memcached" => c.Scope.Get<MemcachedConfig>(),
        "grpc" => c.Scope.Get<GrpcConfig>(),
        _ => c.Scope.Get<ProxyConfig>(),
    };

    /// <summary>What the protocol needs beyond this class, or null for HTTP.</summary>
    protected virtual AppSettings? BuildApp() => null;

    protected virtual bool IsGrpc => false;

    /// <summary>Whether an address with variables can ask for TLS.</summary>
    protected virtual bool MayBeSecure => true;

    /// <summary>Reads an address without variables. Returns null if it is not valid.</summary>
    protected virtual ProxyTarget? ParseTarget(string text) => ProxyTarget.Parse(text);

    /// <summary>Checks the servers of a protocol other than HTTP.</summary>
    protected virtual void CheckServers(ProxyTarget target, UpstreamSet upstreams, List<ConfigProblem> errors)
    {
    }

    protected virtual void SetPass(DirectiveContext c)
    {
        string text = c.Arg(0);
        _pass = c.Directive;
        _target = text;
        if (text.Contains('$', StringComparison.Ordinal))
        {
            _dynamicTarget = ValueTemplate.Compile(c, 0);
            WarnIfClientChooses(c, text);
            return;
        }

        ProxyTarget? target = ParseTarget(text);
        if (target is null)
        {
            c.Error(0, $"\"{text}\" is not an address such as \"{AddressExample}\"");
        }
        else if (target.Uri.StartsWith('?'))
        {
            c.Error(0, "the path in \"proxy_pass\" must start with \"/\"");
        }
    }

    private static void WarnIfClientChooses(DirectiveContext c, string text)
    {
        int start = text.IndexOf("://", StringComparison.Ordinal);
        string host = (start < 0 ? text : text[(start + 3)..]).TrimStart('$', '{');
        string name = new([.. host.TakeWhile(x => char.IsAsciiLetterOrDigit(x) || x == '_')]);
        if (name is "host" or "uri" or "request_uri" or "document_uri" or "args" or "query_string" or "request" or "ssl_server_name"
            || name.StartsWith("http_", StringComparison.Ordinal) || name.StartsWith("arg_", StringComparison.Ordinal)
            || name.StartsWith("cookie_", StringComparison.Ordinal) || (name.Length == 1 && char.IsAsciiDigit(name[0])))
        {
            c.Warn($"\"{c.Directive.Name} {text}\" lets clients choose which server the request goes to, also inside your network; use a \"map\" with the names you allow");
        }
    }

    private static void SetMethod(DirectiveContext c)
    {
        byte[] method = Encoding.UTF8.GetBytes(c.Arg(0));
        if (!HttpSyntax.IsToken(method) || c.Arg(0) == "CONNECT")
        {
            c.Error(0, $"invalid method \"{c.Arg(0)}\"");
        }

        Of(c)._method = method;
    }

    private static void AddHeader(DirectiveContext c)
    {
        byte[] name = Encoding.UTF8.GetBytes(c.Arg(0));
        if (!HttpSyntax.IsToken(name))
        {
            c.Error(0, $"invalid header name \"{c.Arg(0)}\"");
            return;
        }

        if (ValueTemplate.Compile(c, 1) is not { } value)
        {
            return;
        }

        KnownHeader known = KnownHeaders.Find(name);
        bool isEmpty = value is { IsConstant: true, Constant.IsEmpty: true };
        if (!isEmpty && known is not (KnownHeader.Connection or KnownHeader.Upgrade)
            && (known is KnownHeader.ContentLength or KnownHeader.Expect || HeaderRules.IsHopByHop(name, known))
            && !Ascii.EqualsIgnoreCase(name, "proxy-authorization"u8))
        {
            // A wrong length is how one request is smuggled inside another.
            c.Error(0, $"the server writes \"{c.Arg(0)}\" itself; it can only be set to \"\"");
            return;
        }

        if (value.IsConstant && !HttpSyntax.IsFieldValue(value.Constant.Span))
        {
            c.Error(1, "the value contains characters that are not allowed in a header");
            return;
        }

        Of(c)._headers.Add(new SentHeader(name, value));
    }

    private static void AddName(DirectiveContext c, List<byte[]> names)
    {
        byte[] name = Encoding.UTF8.GetBytes(c.Arg(0));
        if (!HttpSyntax.IsToken(name))
        {
            c.Error(0, $"invalid header name \"{c.Arg(0)}\"");
        }

        names.Add(name);
    }

    private static void AddPassed(DirectiveContext c)
    {
        if (c.Arg(0).ToLowerInvariant() is "date" or "server")
        {
            c.Warn($"the server always writes \"{c.Arg(0)}\" itself, so that of the other server is not passed on");
            return;
        }

        AddName(c, Of(c)._passed);
    }

    private static void SetIgnored(DirectiveContext c)
    {
        var ignored = AccelHeaders.None;
        var ignoredByCache = IgnoredHeaders.None;
        for (int i = 0; i < c.ArgCount; i++)
        {
            switch (c.Arg(i).ToLowerInvariant())
            {
                case "x-accel-redirect":
                    ignored |= AccelHeaders.Redirect;
                    break;
                case "x-accel-buffering":
                    ignored |= AccelHeaders.Buffering;
                    break;
                case "x-accel-expires":
                    ignoredByCache |= IgnoredHeaders.AccelExpires;
                    break;
                case "expires":
                    ignoredByCache |= IgnoredHeaders.Expires;
                    break;
                case "cache-control":
                    ignoredByCache |= IgnoredHeaders.CacheControl;
                    break;
                case "set-cookie":
                    ignoredByCache |= IgnoredHeaders.SetCookie;
                    break;
                case "vary":
                    ignoredByCache |= IgnoredHeaders.Vary;
                    break;
                case "x-accel-limit-rate" or "x-accel-charset":
                    // These do nothing here in any case.
                    break;
                default:
                    c.Error(i, $"\"{c.Arg(i)}\" cannot be ignored");
                    break;
            }
        }

        Of(c)._ignored = ignored;
        Of(c)._cacheIgnored = ignoredByCache;
    }

    private static void AddRedirect(DirectiveContext c)
    {
        ProxyConfig settings = Of(c);
        if (c.ArgCount == 1)
        {
            if (c.Arg(0) == "off")
            {
                settings._noRedirect = true;
            }
            else if (c.Arg(0) == "default")
            {
                settings._redirects.Add(null);
            }
            else
            {
                c.Error(0, "\"proxy_redirect\" needs \"default\", \"off\" or two parameters");
            }

            return;
        }

        string from = c.Arg(0);
        ValueTemplate? to = ValueTemplate.Compile(c, 1);
        if (!from.StartsWith('~'))
        {
            ValueTemplate? prefix = ValueTemplate.Compile(c, 0);
            settings._redirects.Add(new RedirectRule(null, [], prefix, to!));
            return;
        }

        bool ignoreCase = from.StartsWith("~*", StringComparison.Ordinal);
        ByteRegex? regex = ByteRegex.Create(from[(ignoreCase ? 2 : 1)..], ignoreCase, out string? error);
        if (regex is null)
        {
            c.Error(0, error!);
            return;
        }

        if (regex.Backtracks)
        {
            c.Warn($"\"{from}\" needs backtracking, which can be slow; it is stopped after 100 ms");
        }

        settings._redirects.Add(new RedirectRule(regex, HttpVariables.Of(c.Scope).DeclareGroups(regex, c.Error), null, to!));
    }

    private static void SetBuffers(DirectiveContext c)
    {
        long count = c.Number(0, 1, 100_000);
        long size = c.Size(1, 1024, 16 * 1024 * 1024);
        Of(c)._buffers = (int)Math.Clamp(count * size / BufferPool.MediumBytes, 2, MaxReadAheadBuffers);
    }

    private static void SetBufferSize(DirectiveContext c)
    {
        const int Max = 32 * 1024;
        long size = c.Size(0, 1024, 16 * 1024 * 1024);
        if (size > Max)
        {
            c.Warn($"\"{c.Directive.Name}\" is limited to {Max / 1024}k");
        }

        Of(c)._headBytes = (int)Math.Min(size, Max);
    }

    private static TimeSpan Timeout(DirectiveContext c)
    {
        TimeSpan time = c.Time(0);
        if (time <= TimeSpan.Zero)
        {
            c.Error(0, $"\"{c.Directive.Name}\" must be more than zero");
        }

        return time;
    }

    private static void SetNext(DirectiveContext c)
    {
        var next = NextUpstream.None;
        for (int i = 0; i < c.ArgCount; i++)
        {
            if (!NextNames.TryGetValue(c.Arg(i), out NextUpstream one))
            {
                c.Error(i, $"unknown condition \"{c.Arg(i)}\"");
            }

            next |= one;
        }

        if (c.ArgCount > 1 && Enumerable.Range(0, c.ArgCount).Any(i => c.Arg(i) == "off"))
        {
            c.Error("\"off\" cannot be used together with conditions");
        }

        Of(c)._next = next;
    }

    private static void SetVersion(DirectiveContext c)
    {
        if (c.Arg(0) is not ("1.1" or "2"))
        {
            c.Error(0, "\"proxy_http_version\" can only be \"1.1\" or \"2\"");
        }

        Of(c)._http2 = c.Arg(0) == "2";
    }

    internal static bool ReadVerify(DirectiveContext c)
    {
        bool verify = c.Flag(0);
        if (!verify)
        {
            c.Warn($"with \"{c.Directive.Name} off\" anyone between the servers can read and change the traffic; name your own authority with \"{c.Directive.Name.Replace("verify", "trusted_certificate", StringComparison.Ordinal)}\" instead");
        }

        return verify;
    }

    internal static void CheckServerName(DirectiveContext c)
    {
        if (!c.Flag(0))
        {
            c.Error($"\"{c.Directive.Name}\" is always on, because the certificate is checked for that name");
        }
    }
}
