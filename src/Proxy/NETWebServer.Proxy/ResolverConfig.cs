using System.Net;
using NETWebServer.Configuration;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>The <c>resolver</c> directives of one block.</summary>
internal sealed class ResolverConfig : IConfigSettings
{
    private static readonly string[] Contexts = ["http", "server", "location", "upstream", "stream", "stream/server", "stream/upstream"];

    private DnsResolverSettings? _servers;
    private TimeSpan? _timeout;

    public static IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new("resolver", Contexts, 1, 16, Set),
        new("resolver_timeout", Contexts, 1, 1, c => c.Scope.Get<ResolverConfig>()._timeout = c.Time(0)),
    ];

    /// <summary>The configured servers, or those of the operating system.</summary>
    public INameResolver Resolver { get; private set; } = null!;

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (ResolverConfig?)outer;
        bool isSame = from is not null && _servers is null && _timeout is null;
        _servers ??= from?._servers;
        _timeout ??= from?._timeout ?? TimeSpan.FromSeconds(30);

        // One object for all blocks with the same settings, because they can share what is found.
        Resolver = isSame ? from!.Resolver : _servers is null ? new SystemResolver() : new DnsResolver(_servers with { Timeout = _timeout.Value });
    }

    private static void Set(DirectiveContext c)
    {
        var servers = new List<IPEndPoint>();
        TimeSpan? valid = null;
        bool useIPv4 = true;
        bool useIPv6 = true;
        bool hasError = false;
        for (int i = 0; i < c.ArgCount; i++)
        {
            string arg = c.Arg(i);
            if (arg.StartsWith("valid=", StringComparison.Ordinal))
            {
                if (!ConfigValue.TryParseTime(arg[6..], out TimeSpan time) || time <= TimeSpan.Zero)
                {
                    c.Error(i, $"invalid time in \"{arg}\"");
                }

                valid = time;
            }
            else if (arg is "ipv4=on" or "ipv4=off")
            {
                useIPv4 = arg == "ipv4=on";
            }
            else if (arg is "ipv6=on" or "ipv6=off")
            {
                useIPv6 = arg == "ipv6=on";
            }
            else if (ProxyTarget.Parse($"http://{arg}") is { Uri: "", SocketPath: null } target
                && ProxyTarget.TryParseAddress(target.Host, target.Port < 0 ? 53 : target.Port) is IPEndPoint address)
            {
                servers.Add(address);
            }
            else
            {
                // A name would have to be looked up first, by a server that nobody named.
                c.Error(i, $"\"{arg}\" is not the address of a DNS server");
                hasError = true;
            }
        }

        if (servers.Count == 0 && !hasError)
        {
            c.Error("\"resolver\" needs the address of a DNS server");
        }

        if (!useIPv4 && !useIPv6)
        {
            c.Error("\"ipv4=off\" and \"ipv6=off\" cannot be used together");
        }

        c.Scope.Get<ResolverConfig>()._servers = new DnsResolverSettings(servers, TimeSpan.FromSeconds(30), valid, useIPv4, useIPv6);
    }
}
