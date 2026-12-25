using System.Net;
using System.Net.Sockets;
using NETWebServer.Core;
using NETWebServer.Configuration;
using NETWebServer.Http;
using NETWebServer.Net;
using NETWebServer.Php.Contracts;
using NETWebServer.Protocols.Cgi;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>What the directives for FastCGI, uwsgi and SCGI have in common.</summary>
internal abstract class AppConfig : ProxyConfig
{
    /// <summary>Sent unless the configuration has a parameter with the same name.</summary>
    private static readonly (string Name, string Value, bool IfNotEmpty)[] Defaults =
    [
        ("REQUEST_METHOD", "$request_method", false),
        ("QUERY_STRING", "$query_string", false),
        ("CONTENT_TYPE", "$content_type", false),
        ("REQUEST_URI", "$request_uri", false),
        ("DOCUMENT_ROOT", "$document_root", false),
        ("SERVER_PROTOCOL", "$server_protocol", false),
        ("REQUEST_SCHEME", "$scheme", false),
        ("HTTPS", "$https", true),
        ("REMOTE_ADDR", "$remote_addr", false),
        ("REMOTE_PORT", "$remote_port", false),
        ("SERVER_ADDR", "$server_addr", false),
        ("SERVER_PORT", "$server_port", false),
        ("SERVER_NAME", "$server_name", false),
    ];

    private List<AppParameter> _parameters = [];
    private List<AppParameter> _defaults = [];
    private Action<string>? _warn;

    public static IReadOnlyList<DirectiveSpec> AppDirectives { get; } =
        [.. FastCgiConfig.Specs, .. UwsgiConfig.Specs, .. ScgiConfig.Specs, .. MemcachedConfig.Specs];

    protected override bool BuffersByDefault => true;

    protected override bool MayBeSecure => false;

    protected override string AddressExample => "host:port\" or \"unix:/path";

    protected abstract CgiProtocol Protocol { get; }

    /// <summary>Defaults for this protocol only.</summary>
    protected abstract IEnumerable<(string Name, string Value, bool IfNotEmpty)> OwnDefaults { get; }

    /// <summary>The parameters to send.</summary>
    protected IReadOnlyList<AppParameter> Parameters =>
        [.. _defaults.Where(d => !_parameters.Exists(p => p.Name == d.Name)), .. _parameters];

    public override void InheritFrom(IConfigSettings? outer)
    {
        base.InheritFrom(outer);
        if (outer is AppConfig from && _parameters.Count == 0)
        {
            // As in nginx, one parameter in a block replaces all of the outer block.
            _parameters = from._parameters;
        }
    }

    protected override ProxyTarget? ParseTarget(string text) => ProxyTarget.ParseServer(text, isSecure: false);

    protected override void SetPass(DirectiveContext c)
    {
        base.SetPass(c);
        _warn = c.Warn;

        // Compiled here, because variables must be known before the configuration is checked.
        _defaults = [];
        foreach ((string name, string value, bool ifNotEmpty) in Defaults.Concat(OwnDefaults))
        {
            if (Compile(c, value) is { } template)
            {
                _defaults.Add(new AppParameter(name, template, ifNotEmpty));
            }
        }
    }

    protected override void CheckServers(ProxyTarget target, UpstreamSet upstreams, List<ConfigProblem> errors) =>
        CheckServers(target, upstreams, errors, Pass!, _warn!);

    /// <summary>These protocols have no usual port, and no protection of their own.</summary>
    internal static void CheckServers(ProxyTarget target, UpstreamSet upstreams, List<ConfigProblem> errors, ConfigDirective pass, Action<string> warn)
    {
        GroupUse? block = target.SocketPath is null && target.Port < 0 ? upstreams.FindBlock(target.Host) : null;
        if (target.SocketPath is null && target.Port < 0 && block is null)
        {
            errors.Add(new ConfigProblem(pass.Location, target.Host.StartsWith(PhpPools.Prefix, StringComparison.Ordinal)
                ? $"there is no php_pool \"{target.Host[PhpPools.Prefix.Length..]}\""
                : $"\"{pass.Name} {pass.Arg(0)}\" needs a port, or an \"upstream\" with that name"));
            return;
        }

        bool isLocal = block is null
            ? target.SocketPath is not null || IsLocal(ProxyTarget.TryParseAddress(target.Host, target.Port), target.Host)
            : block.Settings.Servers.All(s => IsLocal(s.Address, s.Host));
        if (!isLocal && !target.IsSecure)
        {
            warn($"\"{pass.Name} {pass.Arg(0)}\" sends requests over the network without encryption; whoever can reach that port can use the application as this server does");
        }
    }

    protected static ValueTemplate? Compile(DirectiveContext c, string text) => ValueTemplate.Compile(text, c, 0);

    protected static void AddParameter(DirectiveContext c)
    {
        string name = c.Arg(0);
        if (name.Length == 0 || name.AsSpan().ContainsAnyExceptInRange('!', '~') || name.Contains('=', StringComparison.Ordinal))
        {
            c.Error(0, $"invalid name \"{name}\"");
            return;
        }

        if (c.ArgCount == 3 && c.Arg(2) != "if_not_empty")
        {
            c.Error(2, $"invalid parameter \"{c.Arg(2)}\"");
        }

        if (ValueTemplate.Compile(c, 1) is not { } value)
        {
            return;
        }

        if (!value.IsConstant && (name is "PHP_VALUE" or "PHP_ADMIN_VALUE" || (name.StartsWith("UWSGI_", StringComparison.Ordinal) && name != "UWSGI_SCHEME")))
        {
            // These change settings of the application server. Some can make it run any program.
            c.Error(1, $"\"{name}\" cannot contain variables, because clients could then change the settings of the application");
            return;
        }

        if (name is "CONTENT_LENGTH" or "SCGI")
        {
            // Always made from what is really sent. The files that come with nginx set them, so this is no error.
            return;
        }

        List<AppParameter> all = ((AppConfig)Of(c))._parameters;
        all.RemoveAll(p => p.Name == name);

        // An empty path has led PHP-FPM astray before (CVE-2019-11043).
        bool ifNotEmpty = c.ArgCount == 3 || (name == "PATH_INFO" && Of(c) is FastCgiConfig);
        all.Add(new AppParameter(name, value, ifNotEmpty));
    }

    protected static IEnumerable<DirectiveSpec> ForApps(string prefix) =>
        [.. Common(prefix), .. Passing(prefix), new(prefix + "param", All, 2, 3, AddParameter) { Repeatable = true }];

    private static bool IsLocal(EndPoint? address, string host) => address switch
    {
        IPEndPoint ip => IPAddress.IsLoopback(ip.Address),
        UnixDomainSocketEndPoint or PipeEndPoint => true,
        _ => host.Equals("localhost", StringComparison.OrdinalIgnoreCase),
    };
}

/// <summary>The <c>fastcgi_*</c> directives of one block.</summary>
internal sealed class FastCgiConfig : AppConfig
{
    private static readonly Func<Transport, BufferPool, Translator> Wrap = (t, _) => new FastCgiTransport(t);

    private string? _index;
    private ByteRegex? _split;
    private bool? _check;
    private string[]? _extensions;
    private string[]? _denied;
    private ValueTemplate? _root;

    public static IReadOnlyList<DirectiveSpec> Specs { get; } =
    [
        .. ForApps("fastcgi_"),
        new("fastcgi_index", All, 1, 1, c => Mine(c)._index = c.Arg(0)),
        new("fastcgi_split_path_info", ["location"], 1, 1, SetSplit),
        new("fastcgi_script_check", All, 1, 1, SetCheck),
        new("fastcgi_script_extensions", All, 1, 16, SetExtensions),
        new("php_deny", All, 1, 64, SetDenied),
        new("fastcgi_keep_conn", All, 1, 1, CheckKeep),
    ];

    protected override CgiProtocol Protocol => CgiProtocol.FastCgi;

    protected override IEnumerable<(string Name, string Value, bool IfNotEmpty)> OwnDefaults =>
    [
        ("SCRIPT_NAME", "$fastcgi_script_name", false),
        ("SCRIPT_FILENAME", "$document_root$fastcgi_script_name", false),
        ("DOCUMENT_URI", "$document_uri", false),
        ("PATH_INFO", "$fastcgi_path_info", true),
        ("GATEWAY_INTERFACE", "CGI/1.1", false),
        ("SERVER_SOFTWARE", "NETWebServer", false),

        // PHP refuses to run without it, as a protection against direct calls.
        ("REDIRECT_STATUS", "200", false),
    ];

    public override void InheritFrom(IConfigSettings? outer)
    {
        base.InheritFrom(outer);
        var from = outer as FastCgiConfig;
        _index ??= from?._index;
        _check ??= from?._check ?? true;
        _extensions ??= from?._extensions ?? [".php"];
        _denied ??= from?._denied ?? [];
    }

    /// <summary>Also knows <c>php:name</c>, the name of a <c>php_pool</c>.</summary>
    protected override ProxyTarget? ParseTarget(string text) =>
        text.StartsWith(PhpPools.Prefix, StringComparison.Ordinal) && PhpPool.IsName(text[PhpPools.Prefix.Length..])
            ? new ProxyTarget(false, text, -1, text, "", null)
            : base.ParseTarget(text);

    protected override void SetPass(DirectiveContext c)
    {
        base.SetPass(c);
        _root = Compile(c, "$document_root");
    }

    protected override AppSettings BuildApp()
    {
        AppParameter[] parameters = [.. Parameters];
        return new AppSettings
        {
            Protocol = Protocol,
            Wrap = Wrap,
            Parameters = parameters,
            Index = System.Text.Encoding.UTF8.GetBytes(_index ?? ""),
            Split = _split,
            CheckedScript = _check!.Value ? Array.Find(parameters, p => p.Name == "SCRIPT_FILENAME")?.Value : null,
            DocumentRoot = _root,
            ScriptExtensions = _extensions!,
            DeniedFolders = _denied!,
        };
    }

    private static FastCgiConfig Mine(DirectiveContext c) => c.Scope.Get<FastCgiConfig>();

    private static void SetSplit(DirectiveContext c)
    {
        ByteRegex? regex = ByteRegex.Create(c.Arg(0), ignoreCase: false, out string? error);
        if (regex is null)
        {
            c.Error(0, error!);
        }
        else if (regex.GroupCount != 2)
        {
            c.Error(0, "the expression needs two groups in brackets: the script, and the rest of the path");
        }
        else if (regex.Backtracks)
        {
            c.Warn($"\"{c.Arg(0)}\" needs backtracking, which can be slow; it is stopped after 100 ms");
        }

        Mine(c)._split = regex;
    }

    private static void SetCheck(DirectiveContext c)
    {
        bool check = c.Flag(0);
        if (!check)
        {
            c.Warn("with \"fastcgi_script_check off\" only the settings of PHP decide which files run as scripts; an uploaded picture may be enough to run code");
        }

        Mine(c)._check = check;
    }

    private static void SetExtensions(DirectiveContext c)
    {
        var all = new string[c.ArgCount];
        for (int i = 0; i < all.Length; i++)
        {
            all[i] = c.Arg(i);
            if (all[i].Length < 2 || all[i][0] != '.' || all[i].AsSpan(1).ContainsAny("/\\ ."))
            {
                c.Error(i, $"\"{all[i]}\" is not an ending such as \".php\"");
            }
        }

        Mine(c)._extensions = all;
    }

    private static void SetDenied(DirectiveContext c)
    {
        var all = new string[c.ArgCount];
        for (int i = 0; i < all.Length; i++)
        {
            string[] names = c.Arg(i).Split('/', '\\', StringSplitOptions.RemoveEmptyEntries);
            if (names.Length == 0 || Array.Exists(names, n => n is "." or ".." || n.Contains(':', StringComparison.Ordinal)))
            {
                c.Error(i, $"\"{c.Arg(i)}\" is not a folder inside the document root, such as \"wp-content/uploads\"");
            }

            all[i] = string.Join(Path.DirectorySeparatorChar, names) + Path.DirectorySeparatorChar;
        }

        Mine(c)._denied = all;
    }

    private static void CheckKeep(DirectiveContext c)
    {
        if (c.Flag(0))
        {
            c.Error("\"fastcgi_keep_conn on\" is not supported: a waiting connection blocks a PHP process, and it has made attacks on PHP possible");
        }
    }
}

/// <summary>The <c>uwsgi_*</c> directives of one block.</summary>
internal sealed class UwsgiConfig : AppConfig
{
    private static readonly Func<Transport, BufferPool, Translator> Wrap = (t, _) => new Translator(t);

    private byte? _modifier1;
    private byte? _modifier2;

    public static IReadOnlyList<DirectiveSpec> Specs { get; } =
    [
        .. ForApps("uwsgi_"),
        .. Tls("uwsgi_"),
        new("uwsgi_modifier1", All, 1, 1, SetModifier),
        new("uwsgi_modifier2", All, 1, 1, c => Mine(c)._modifier2 = (byte)c.Number(0, 0, 255)),
    ];

    protected override CgiProtocol Protocol => CgiProtocol.Uwsgi;

    protected override string AddressExample => "host:port\", \"suwsgi://host:port\" or \"unix:/path";

    protected override IEnumerable<(string Name, string Value, bool IfNotEmpty)> OwnDefaults =>
        [("PATH_INFO", "$document_uri", false), ("SCRIPT_NAME", "", false)];

    public override void InheritFrom(IConfigSettings? outer)
    {
        base.InheritFrom(outer);
        var from = outer as UwsgiConfig;
        _modifier1 ??= from?._modifier1;
        _modifier2 ??= from?._modifier2;
    }

    protected override ProxyTarget? ParseTarget(string text) =>
        text.StartsWith("suwsgi://", StringComparison.OrdinalIgnoreCase) ? ProxyTarget.ParseServer(text[9..], isSecure: true)
        : ProxyTarget.ParseServer(text.StartsWith("uwsgi://", StringComparison.OrdinalIgnoreCase) ? text[8..] : text, isSecure: false);

    protected override AppSettings BuildApp() => new()
    {
        Protocol = Protocol,
        Wrap = Wrap,
        Parameters = [.. Parameters],
        Modifier1 = _modifier1 ?? 0,
        Modifier2 = _modifier2 ?? 0,
    };

    private static UwsgiConfig Mine(DirectiveContext c) => c.Scope.Get<UwsgiConfig>();

    private static void SetModifier(DirectiveContext c)
    {
        long modifier = c.Number(0, 0, 255);
        if (modifier is not (0 or 5 or 6 or 7 or 8 or 9 or 14 or 15 or 30))
        {
            // Others run code from the request, reload the server or reach its queues.
            c.Error(0, $"\"uwsgi_modifier1 {modifier}\" is not allowed; only 0, 5, 6, 7, 8, 9, 14, 15 and 30 are requests to an application");
        }

        Mine(c)._modifier1 = (byte)modifier;
    }
}

/// <summary>The <c>scgi_*</c> directives of one block.</summary>
internal sealed class ScgiConfig : AppConfig
{
    private static readonly Func<Transport, BufferPool, Translator> Wrap = (t, _) => new Translator(t);

    public static IReadOnlyList<DirectiveSpec> Specs { get; } = [.. ForApps("scgi_")];

    protected override CgiProtocol Protocol => CgiProtocol.Scgi;

    protected override IEnumerable<(string Name, string Value, bool IfNotEmpty)> OwnDefaults =>
        [("DOCUMENT_URI", "$document_uri", false), ("PATH_INFO", "$document_uri", false), ("SCRIPT_NAME", "", false)];

    protected override AppSettings BuildApp() => new() { Protocol = Protocol, Wrap = Wrap, Parameters = [.. Parameters] };
}

/// <summary>The <c>memcached_*</c> directives of one block.</summary>
internal sealed class MemcachedConfig : ProxyConfig
{
    private static readonly Func<Transport, BufferPool, Translator> Wrap = (t, _) => new MemcachedTransport(t);

    private uint? _gzipFlag;
    private ValueTemplate? _key;
    private Action<string>? _warn;

    public static IReadOnlyList<DirectiveSpec> Specs { get; } =
    [
        .. Common("memcached_"),
        new("memcached_gzip_flag", All, 1, 1, c => c.Scope.Get<MemcachedConfig>()._gzipFlag = (uint)c.Number(0, 0, uint.MaxValue)),
    ];

    protected override bool MayBeSecure => false;

    protected override string AddressExample => "host:port\" or \"unix:/path";

    public override void InheritFrom(IConfigSettings? outer)
    {
        base.InheritFrom(outer);
        _gzipFlag ??= (outer as MemcachedConfig)?._gzipFlag;
    }

    protected override ProxyTarget? ParseTarget(string text) => ProxyTarget.ParseServer(text, isSecure: false);

    protected override void SetPass(DirectiveContext c)
    {
        base.SetPass(c);
        _warn = c.Warn;
        _key = ValueTemplate.Compile("$memcached_key", c, 0);
    }

    protected override void CheckServers(ProxyTarget target, UpstreamSet upstreams, List<ConfigProblem> errors) =>
        AppConfig.CheckServers(target, upstreams, errors, Pass!, _warn!);

    protected override AppSettings BuildApp() => new() { Wrap = Wrap, Key = _key, GzipFlag = _gzipFlag ?? 0 };
}
