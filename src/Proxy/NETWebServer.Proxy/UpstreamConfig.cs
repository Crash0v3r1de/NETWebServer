using System.Net;
using System.Net.Sockets;
using NETWebServer.Configuration;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>One <c>upstream</c> block.</summary>
internal sealed class UpstreamConfig : IConfigSettings
{
    private const string Block = "upstream";
    private static readonly string[] Inside = [Block];

    private readonly List<(UpstreamServer Server, bool Resolve)> _servers = [];
    private bool _hasError;
    private int? _maxIdle;
    private int? _requests;
    private TimeSpan? _maxAge;
    private TimeSpan? _idleTimeout;
    private int _queue;
    private TimeSpan _queueTimeout = TimeSpan.FromSeconds(60);

    public static IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new(Block, ["http"], 1, 1, Open) { Opens = Block, Repeatable = true },
        new("server", Inside, 1, 10, AddServer) { Repeatable = true },
        new("keepalive", Inside, 1, 1, c => Of(c)._maxIdle = (int)c.Number(0, 0, 100_000)),
        new("keepalive_requests", Inside, 1, 1, c => Of(c)._requests = (int)c.Number(0, 1, int.MaxValue)),
        new("keepalive_time", Inside, 1, 1, c => Of(c)._maxAge = c.Time(0)),
        new("keepalive_timeout", Inside, 1, 1, c => Of(c)._idleTimeout = c.Time(0)),
        new("queue", Inside, 1, 2, SetQueue),

        // All requests are handled by one process, so there is nothing to share.
        new("zone", Inside, 1, 2, _ => { }),
    ];

    public void InheritFrom(IConfigSettings? outer)
    {
    }

    public UpstreamSettings Build(string name, INameResolver resolver)
    {
        var system = new SystemResolver();
        bool closes = _idleTimeout == TimeSpan.Zero;
        var settings = new UpstreamSettings(name, [.. _servers.Select(s => s.Server with { Resolver = s.Resolve ? resolver : system })])
        {
            QueueLength = _queue,
            QueueTimeout = _queueTimeout,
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
