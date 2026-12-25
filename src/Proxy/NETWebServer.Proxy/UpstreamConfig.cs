using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Http;
using NETWebServer.Protocols.Http1;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>One <c>upstream</c> block.</summary>
internal sealed class UpstreamConfig : IConfigSettings
{
    private const string Block = "upstream";
    private const string StreamBlock = "stream/upstream";
    private static readonly string[] Inside = [Block];

    /// <summary>The most places on the ring of a consistent hash, for all servers together.</summary>
    private const int MaxHashWeight = 10_000;

    private const int MinStickyKeyBytes = 32;

    private readonly List<(UpstreamServer Server, bool Resolve)> _servers = [];
    private bool _hasError;
    private int? _maxIdle;
    private int? _requests;
    private TimeSpan? _maxAge;
    private TimeSpan? _idleTimeout;
    private int _queue;
    private TimeSpan _queueTimeout = TimeSpan.FromSeconds(60);
    private ConfigDirective? _methodLine;
    private BalancingMethod _method;
    private ValueTemplate? _key;
    private StickyCookie? _sticky;
    private byte[]? _stickyKey;
    private CircuitBreakerSettings? _breaker;
    private RetryBudgetSettings? _retryBudget = new(20, 100);
    private HealthCheckSettings? _health;
    private ConfigDirective? _healthLine;
    private bool _healthOverTls;
    private string? _healthMatch;

    public static IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new(Block, ["http"], 1, 1, Open) { Opens = Block, Repeatable = true },
        new("server", Inside, 1, 12, AddServer) { Repeatable = true },
        new("least_conn", Inside, 0, 0, c => SetMethod(c, BalancingMethod.LeastConnections)),
        new("ip_hash", Inside, 0, 0, c => SetMethod(c, BalancingMethod.ClientAddress)),
        new("hash", Inside, 1, 2, SetHash),
        new("random", Inside, 0, 2, SetRandom),
        new("least_time", Inside, 1, 1, c => SetMethod(c, ReadTime(c, 0, c.Arg(0), BalancingMethod.LeastTimeToHead, BalancingMethod.LeastTimeToEnd))),
        new("sticky", Inside, 2, 9, SetSticky),
        new("health_check", Inside, 0, 13, SetHealthCheck),
        new("circuit_breaker", Inside, 0, 5, SetBreaker),
        new("retry_budget", Inside, 1, 2, SetRetryBudget),
        new("keepalive", Inside, 1, 1, c => Of(c)._maxIdle = (int)c.Number(0, 0, 100_000)),
        new("keepalive_requests", Inside, 1, 1, c => Of(c)._requests = (int)c.Number(0, 1, int.MaxValue)),
        new("keepalive_time", Inside, 1, 1, c => Of(c)._maxAge = c.Time(0)),
        new("keepalive_timeout", Inside, 1, 1, c => Of(c)._idleTimeout = c.Time(0)),
        new("queue", Inside, 1, 2, SetQueue),

        // All requests are handled by one process, so there is nothing to share.
        new("zone", Inside, 1, 2, _ => { }),
    ];

    /// <summary>What an <c>upstream</c> in a <c>stream</c> block can have, without the ways to balance that look at requests.</summary>
    public static IReadOnlyList<DirectiveSpec> StreamDirectives { get; } =
    [
        new(Block, ["stream"], 1, 1, Open) { Opens = StreamBlock, Repeatable = true },
        .. Directives.Where(d => d.Name is "server" or "least_conn" or "random" or "circuit_breaker" or "zone").Select(d => d with { Contexts = [StreamBlock] }),
        new("health_check", [StreamBlock], 0, 13, SetStreamHealthCheck),
    ];

    public void InheritFrom(IConfigSettings? outer)
    {
    }

    public ValueTemplate? Key => _key;

    public StickyCookie? Sticky => _sticky;

    /// <summary>Puts the settings together, once every directive is known.</summary>
    /// <param name="name">The name of the group.</param>
    /// <param name="scope">The block.</param>
    /// <param name="upstreams">Loads certificates for health checks.</param>
    /// <param name="errors">Gets problems.</param>
    public UpstreamSettings Build(string name, ConfigScope scope, UpstreamSet upstreams, List<ConfigProblem> errors)
    {
        INameResolver resolver = scope.Get<ResolverConfig>().Resolver;
        var system = new SystemResolver();
        bool closes = _idleTimeout == TimeSpan.Zero;
        var settings = new UpstreamSettings(name, [.. _servers.Select(s => s.Server with { Resolver = s.Resolve ? resolver : system })])
        {
            QueueLength = _queue,
            QueueTimeout = _queueTimeout,
            Method = _method,
            Breaker = _breaker,
            RetryBudget = _retryBudget,
            IsSticky = _sticky is not null,
            StickyKey = _stickyKey is null ? null : (ReadOnlyMemory<byte>)_stickyKey,
            HealthCheck = BuildHealthCheck(scope, upstreams, errors),
        };
        return settings with
        {
            MaxIdle = closes ? 0 : _maxIdle ?? settings.MaxIdle,
            RequestsPerConnection = _requests ?? settings.RequestsPerConnection,
            MaxAge = _maxAge ?? settings.MaxAge,
            IdleTimeout = closes ? settings.IdleTimeout : _idleTimeout ?? settings.IdleTimeout,
        };
    }

    public void Check(ConfigScope scope, List<ConfigProblem> errors)
    {
        ConfigDirective block = scope.Directive!;
        if (_servers.Count == 0 && !_hasError)
        {
            errors.Add(new ConfigProblem(block.Location, $"upstream \"{block.Arg(0)}\" has no servers"));
        }
        else if (!_hasError && _servers.TrueForAll(s => s.Server.IsBackup))
        {
            errors.Add(new ConfigProblem(block.Location, $"upstream \"{block.Arg(0)}\" has only backup servers"));
        }

        if (_methodLine is not { } line)
        {
            return;
        }

        // The same rules as in nginx: these methods find a server by its place among the others.
        if (_method is not (BalancingMethod.LeastConnections or BalancingMethod.LeastTimeToHead or BalancingMethod.LeastTimeToEnd))
        {
            if (_servers.Exists(s => s.Server.IsBackup))
            {
                errors.Add(new ConfigProblem(line.Location, $"\"{line.Name}\" does not support \"backup\" servers"));
            }

            if (_servers.Exists(s => s.Server.SlowStart > TimeSpan.Zero))
            {
                errors.Add(new ConfigProblem(line.Location, $"\"{line.Name}\" does not support \"slow_start\""));
            }
        }

        if (_method == BalancingMethod.ConsistentHash && _servers.Sum(s => (long)s.Server.Weight) > MaxHashWeight)
        {
            errors.Add(new ConfigProblem(line.Location, $"with \"consistent\" all weights together must not be more than {MaxHashWeight}"));
        }
    }

    private HealthCheckSettings? BuildHealthCheck(ConfigScope scope, UpstreamSet upstreams, List<ConfigProblem> errors)
    {
        if (_health is not { } check)
        {
            return null;
        }

        if (_healthMatch is { } name)
        {
            ConfigScope? match = scope.Outer!.Children.FirstOrDefault(s => s.Context == "match" && s.Directive!.Arg(0) == name);
            if (match is null)
            {
                errors.Add(new ConfigProblem(_healthLine!.Location, $"there is no \"match {name}\" block"));
            }

            check = check with { Rule = match?.Get<HealthMatch>() };
        }

        bool isGrpc = check.GrpcService is not null;
        if (isGrpc && _healthMatch is not null)
        {
            errors.Add(new ConfigProblem(_healthLine!.Location, "\"match\" cannot be used with \"type=grpc\", because the health service of gRPC gives the result itself"));
        }

        // The certificates and rules of the "proxy_ssl_*" or "grpc_ssl_*" lines around the block.
        ProxyConfig tls = isGrpc ? scope.Outer!.Get<GrpcConfig>() : scope.Outer!.Get<ProxyConfig>();
        return _healthOverTls ? check with { Tls = tls.LoadTls(upstreams, _healthLine!, errors, http2: isGrpc) } : check;
    }

    private static UpstreamConfig Of(DirectiveContext c) => c.Scope.Get<UpstreamConfig>();

    private static void Open(DirectiveContext c)
    {
        if (ProxyTarget.Parse($"http://{c.Arg(0)}") is not { Uri: "", Port: < 0 })
        {
            c.Error(0, $"\"{c.Arg(0)}\" cannot be the name of an upstream");
        }
    }

    private static void AddServer(DirectiveContext c)
    {
        string name = c.Arg(0);
        if (ProxyTarget.Parse($"http://{name}") is not { Uri: "" } target)
        {
            c.Error(0, $"\"{name}\" is not the address of a server");
            Of(c)._hasError = true;
            return;
        }

        if (c.Scope.Context == StreamBlock && target is { Port: < 0, SocketPath: null })
        {
            c.Error(0, $"\"{name}\" needs a port");
        }

        int port = target.Port < 0 ? target.DefaultPort : target.Port;
        EndPoint? address = target.SocketPath is { } path ? new UnixDomainSocketEndPoint(path) : ProxyTarget.TryParseAddress(target.Host, port);
        var server = new UpstreamServer(name, address, target.Host, port);
        bool resolve = false;
        for (int i = 1; i < c.ArgCount; i++)
        {
            string arg = c.Arg(i);
            int equals = arg.IndexOf('=', StringComparison.Ordinal);
            string value = equals < 0 ? "" : arg[(equals + 1)..];
            bool isNumber = ConfigValue.TryParseDigits(value, out long number) && number <= 1_000_000;
            switch (equals < 0 ? arg : arg[..equals])
            {
                case "weight" when isNumber && number > 0:
                    server = server with { Weight = (int)number };
                    break;
                case "max_conns" when isNumber:
                    server = server with { MaxConnections = (int)number };
                    break;
                case "max_fails" when isNumber:
                    server = server with { MaxFails = (int)number };
                    break;
                case "fail_timeout" when ConfigValue.TryParseTime(value, out TimeSpan time):
                    server = server with { FailTimeout = time };
                    break;
                case "backup" when equals < 0:
                    server = server with { IsBackup = true };
                    break;
                case "down" when equals < 0:
                    server = server with { IsDown = true };
                    break;
                case "drain" when equals < 0:
                    server = server with { IsDraining = true };
                    break;
                case "slow_start" when ConfigValue.TryParseTime(value, out TimeSpan slow):
                    server = server with { SlowStart = slow };
                    break;
                case "resolve" when equals < 0:
                    resolve = true;
                    break;
                default:
                    c.Error(i, $"invalid parameter \"{arg}\"");
                    break;
            }
        }

        Of(c)._servers.Add((server, resolve));
    }

    internal static void SetMethod(DirectiveContext c, BalancingMethod method)
    {
        UpstreamConfig config = Of(c);
        if (config._methodLine is { } earlier)
        {
            c.Error($"\"{earlier.Name}\" has already chosen how to balance");
        }

        config._methodLine = c.Directive;
        config._method = method;
    }

    private static void SetHash(DirectiveContext c)
    {
        bool isConsistent = c.ArgCount == 2;
        if (isConsistent && c.Arg(1) != "consistent")
        {
            c.Error(1, $"invalid parameter \"{c.Arg(1)}\"");
        }

        SetMethod(c, isConsistent ? BalancingMethod.ConsistentHash : BalancingMethod.Hash);
        Of(c)._key = ValueTemplate.Compile(c, 0);
    }

    private static void SetRandom(DirectiveContext c)
    {
        BalancingMethod method = c.ArgCount == 0 ? BalancingMethod.Random : BalancingMethod.RandomLeastConnections;
        if (c.ArgCount > 0 && c.Arg(0) != "two")
        {
            c.Error(0, $"invalid parameter \"{c.Arg(0)}\"");
        }
        else if (c.ArgCount == 2 && c.Arg(1) != "least_conn")
        {
            string time = c.Arg(1).StartsWith("least_time=", StringComparison.Ordinal) ? c.Arg(1)[11..] : "";
            method = ReadTime(c, 1, time, BalancingMethod.RandomLeastTimeToHead, BalancingMethod.RandomLeastTimeToEnd);
        }

        SetMethod(c, method);
    }

    private static BalancingMethod ReadTime(DirectiveContext c, int arg, string text, BalancingMethod head, BalancingMethod end)
    {
        if (text is not ("header" or "last_byte"))
        {
            c.Error(arg, $"invalid parameter \"{c.Arg(arg)}\"");
        }

        return text == "last_byte" ? end : head;
    }

    /// <summary>Reads <c>name=value</c> parameters. The action returns false for one that is not valid.</summary>
    private static void ReadParameters(DirectiveContext c, int first, Func<string, string, bool> read)
    {
        for (int i = first; i < c.ArgCount; i++)
        {
            string arg = c.Arg(i);
            int equals = arg.IndexOf('=', StringComparison.Ordinal);
            if (!read(equals < 0 ? arg : arg[..(equals + 1)], equals < 0 ? "" : arg[(equals + 1)..]))
            {
                c.Error(i, $"invalid parameter \"{arg}\"");
            }
        }
    }

    private static bool TryNumber(string text, long min, long max, out int number)
    {
        bool isValid = ConfigValue.TryParseDigits(text, out long value) && value >= min && value <= max;
        number = isValid ? (int)value : 0;
        return isValid;
    }

    private static bool TryTime(string text, out TimeSpan time) =>
        ConfigValue.TryParseTime(text, out time) && time > TimeSpan.Zero && time <= TimeSpan.FromDays(365);

    private static bool TryPercent(string text, out int percent)
    {
        percent = 0;
        return text.EndsWith('%') && TryNumber(text[..^1], 1, 100, out percent);
    }

    private static void SetSticky(DirectiveContext c)
    {
        byte[] name = Encoding.UTF8.GetBytes(c.Arg(1));
        if (c.Arg(0) != "cookie" || !HttpSyntax.IsToken(name))
        {
            c.Error(0, "\"sticky\" must be \"sticky cookie\" with a name");
            return;
        }

        string path = "/";
        string domain = "";
        string sameSite = "Lax";
        bool isSecure = false;
        TimeSpan? expires = null;
        ReadParameters(c, 2, (parameter, value) =>
        {
            switch (parameter)
            {
                case "expires=" when value == "max":
                    // Browsers keep no cookie for longer than this.
                    expires = TimeSpan.FromDays(400);
                    return true;
                case "expires=" when TryTime(value, out TimeSpan time):
                    expires = time;
                    return true;
                case "path=" when IsAttribute(value):
                    path = value;
                    return true;
                case "domain=" when IsAttribute(value):
                    domain = $"; Domain={value}";
                    return true;
                case "samesite=" when value is "strict" or "lax" or "none":
                    sameSite = char.ToUpperInvariant(value[0]) + value[1..];
                    return true;
                case "secure":
                    isSecure = true;
                    return true;
                case "httponly":
                    // Always so.
                    return true;
                case "key=" when value.Length > 0:
                    Of(c)._stickyKey = ReadStickyKey(c, value);
                    return true;
                default:
                    return false;
            }
        });

        // Browsers refuse "None" without "Secure".
        Of(c)._sticky = new StickyCookie(name, $"{domain}; Path={path}; HttpOnly; SameSite={sameSite}", expires, isSecure || sameSite == "None");

        static bool IsAttribute(string value) => value.Length > 0 && value.All(x => x is > ' ' and < (char)127 and not (';' or ','));
    }

    private static byte[]? ReadStickyKey(DirectiveContext c, string file)
    {
        string path = TlsSettings.KeyPath(c, c.Document.ResolveConfigPath(file));
        try
        {
            byte[] content = File.ReadAllBytes(path);
            if (content.Length >= MinStickyKeyBytes)
            {
                return SHA256.HashData(content);
            }

            c.Error($"the key \"{path}\" is too short; it needs at least {MinStickyKeyBytes} random bytes");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Reported by KeyPath already.
        }

        return null;
    }

    private static void SetHealthCheck(DirectiveContext c)
    {
        string? uri = "/";
        TimeSpan? jitter = null;
        var check = new HealthCheckSettings();
        ReadParameters(c, 0, (parameter, value) =>
        {
            switch (parameter)
            {
                case "uri=" when value.StartsWith('/') && HttpSyntax.IsTarget(Encoding.UTF8.GetBytes(value)):
                    uri = value;
                    return true;
                case "host=" when HttpSyntax.IsHost(Encoding.UTF8.GetBytes(value)):
                    check = check with { Host = value };
                    return true;
                case "type=" when value is "http" or "https" or "tcp" or "grpc" or "grpcs":
                    Of(c)._healthOverTls = value is "https" or "grpcs";
                    check = check with { GrpcService = value.StartsWith('g') ? check.GrpcService ?? "" : null };
                    uri = value == "tcp" ? null : uri;
                    return true;
                case "grpc_service=" when value.Length <= 120 && Encoding.UTF8.GetByteCount(value) <= 120:
                    if (check.GrpcService is null)
                    {
                        c.Error("\"grpc_service\" needs \"type=grpc\" or \"type=grpcs\" before it");
                    }

                    check = check with { GrpcService = value };
                    return true;
                case "interval=" when TryTime(value, out TimeSpan time) && time >= TimeSpan.FromSeconds(1):
                    check = check with { Interval = time };
                    return true;
                case "jitter=" when ConfigValue.TryParseTime(value, out TimeSpan time) && time <= TimeSpan.FromDays(1):
                    jitter = time;
                    return true;
                case "timeout=" when TryTime(value, out TimeSpan time) && time <= TimeSpan.FromHours(1):
                    check = check with { Timeout = time };
                    return true;
                case "fails=" when TryNumber(value, 1, 1000, out int number):
                    check = check with { Fails = number };
                    return true;
                case "passes=" when TryNumber(value, 1, 1000, out int number):
                    check = check with { Passes = number };
                    return true;
                case "port=" when TryNumber(value, 1, 65535, out int number):
                    check = check with { Port = number };
                    return true;
                case "match=" when value.Length > 0:
                    Of(c)._healthMatch = value;
                    return true;
                case "mandatory":
                    check = check with { IsMandatory = true };
                    return true;
                default:
                    return false;
            }
        });
        Of(c)._healthLine = c.Directive;
        Of(c)._health = check with { Uri = uri, Jitter = jitter ?? check.Interval / 10 };
    }

    private static void SetStreamHealthCheck(DirectiveContext c)
    {
        SetHealthCheck(c);
        UpstreamConfig config = Of(c);
        string? type = c.Directive.Args.Select(a => a.Value).LastOrDefault(a => a.StartsWith("type=", StringComparison.Ordinal));
        if (type is null)
        {
            config._health = config._health! with { Uri = null };
        }
        else if (type is not ("type=tcp" or "type=http"))
        {
            c.Error("in a \"stream\" block the \"type\" must be \"tcp\" or \"http\"");
        }

        if (config._healthMatch is not null)
        {
            c.Error("\"match\" can be used only in a \"http\" block");
        }
    }

    private static void SetBreaker(DirectiveContext c)
    {
        var breaker = new CircuitBreakerSettings(50, 20, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), 50);
        ReadParameters(c, 0, (parameter, value) =>
        {
            int number;
            switch (parameter)
            {
                case "errors=" when TryPercent(value, out number):
                    breaker = breaker with { ErrorPercent = number };
                    return true;
                case "requests=" when TryNumber(value, 1, 1_000_000, out number):
                    breaker = breaker with { MinRequests = number };
                    return true;
                case "window=" when TryTime(value, out TimeSpan time) && time <= TimeSpan.FromHours(1):
                    breaker = breaker with { Window = time };
                    return true;
                case "time=" when TryTime(value, out TimeSpan time) && time <= TimeSpan.FromDays(1):
                    breaker = breaker with { OpenTime = time };
                    return true;
                case "max_ejected=" when TryPercent(value, out number):
                    breaker = breaker with { MaxEjectedPercent = number };
                    return true;
                default:
                    return false;
            }
        });
        Of(c)._breaker = breaker;
    }

    private static void SetRetryBudget(DirectiveContext c)
    {
        if (c.Arg(0) == "off" && c.ArgCount == 1)
        {
            Of(c)._retryBudget = null;
            return;
        }

        int minimum = 100;
        if (!TryPercent(c.Arg(0), out int percent))
        {
            c.Error(0, $"\"retry_budget\" must be a share such as \"20%\", or \"off\", not \"{c.Arg(0)}\"");
        }

        ReadParameters(c, 1, (parameter, value) => parameter == "min=" && TryNumber(value, 0, 1_000_000, out minimum));
        Of(c)._retryBudget = new RetryBudgetSettings(percent, minimum);
    }

    private static void SetQueue(DirectiveContext c)
    {
        Of(c)._queue = (int)c.Number(0, 1, 100_000);
        if (c.ArgCount == 2)
        {
            if (!c.Arg(1).StartsWith("timeout=", StringComparison.Ordinal) || !ConfigValue.TryParseTime(c.Arg(1)[8..], out TimeSpan time) || time <= TimeSpan.Zero)
            {
                c.Error(1, $"invalid parameter \"{c.Arg(1)}\"");
                return;
            }

            Of(c)._queueTimeout = time;
        }
    }
}
