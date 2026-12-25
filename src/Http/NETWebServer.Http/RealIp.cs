using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Net;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http;

/// <summary>
/// The <c>set_real_ip_from</c> and <c>real_ip_*</c> directives: which load balancers and proxies
/// may say who the client is, and how they say it.
/// </summary>
public sealed class RealIpSettings : IConfigSettings
{
    private List<AddressRange> _trusted = [];
    private byte[]? _header;
    private bool? _recursive;

    public static IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        .. TrustDirectives("http", "server"),
        new("real_ip_header", ["http", "server"], 1, 1, SetHeader),
        new("real_ip_recursive", ["http", "server"], 1, 1, c => c.Scope.Get<RealIpSettings>()._recursive = c.Flag(0)),
    ];

    /// <summary>The directive that names load balancers, for the given blocks.</summary>
    public static IReadOnlyList<DirectiveSpec> TrustDirectives(params string[] contexts) =>
        [new("set_real_ip_from", contexts, 1, 1, AddTrusted) { Repeatable = true }];

    /// <summary>The networks of the load balancers.</summary>
    public IReadOnlyList<AddressRange> Trusted => _trusted;

    /// <summary>The name of the header, or empty for the PROXY protocol.</summary>
    internal byte[] Header => _header!;

    /// <summary>Whether to skip trusted addresses in the header, to find the first one that is not.</summary>
    internal bool IsRecursive => _recursive!.Value;

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (RealIpSettings?)outer;
        _trusted = _trusted.Count > 0 || from is null ? _trusted : from._trusted;
        _header ??= from?._header ?? "X-Real-IP"u8.ToArray();
        _recursive ??= from?._recursive ?? false;
    }

    public static bool Contains(IReadOnlyList<AddressRange> ranges, ClientAddress client)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        UInt128 address = AddressRange.KeyOf(client);
        for (int i = 0; i < ranges.Count; i++)
        {
            if (ranges[i].Contains(address))
            {
                return true;
            }
        }

        return false;
    }

    private static void AddTrusted(DirectiveContext context)
    {
        IReadOnlyList<AddressRange> ranges = AddressRange.Parse(context.Arg(0), out bool hasHostBits);
        if (ranges.Count == 0)
        {
            context.Error(0, $"\"{context.Arg(0)}\" is not an address or a network");
        }
        else if (hasHostBits)
        {
            context.Error(0, $"network \"{context.Arg(0)}\" has address bits outside its prefix");
        }
        else if (ranges.Any(r => r.PrefixLength is 0 or AddressRange.Ipv4Prefix))
        {
            context.Warn($"\"set_real_ip_from {context.Arg(0)}\" lets every client choose the address it appears with, in logs, limits and access rules");
        }

        context.Scope.Get<RealIpSettings>()._trusted.AddRange(ranges);
    }

    private static void SetHeader(DirectiveContext context)
    {
        byte[] name = Encoding.UTF8.GetBytes(context.Arg(0));
        if (!HttpSyntax.IsToken(name))
        {
            context.Error(0, $"invalid header name \"{context.Arg(0)}\"");
        }

        context.Scope.Get<RealIpSettings>()._header = context.Arg(0) == "proxy_protocol" ? [] : name;
    }
}

/// <summary>Replaces the address of a trusted proxy with that of the client behind it.</summary>
internal sealed class RealIpHandler(RealIpSettings settings) : IPhaseHandler
{
    public ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        // Internal redirects come here again, but the client stays the same.
        if (!exchange.IsPeerTrusted && RealIpSettings.Contains(settings.Trusted, exchange.Peer))
        {
            exchange.TrustPeer(settings.Header.Length == 0 ? exchange.Preface?.Source : FromHeader(exchange));
        }

        return new ValueTask<PhaseResult>(PhaseResult.Next);
    }

    /// <summary>
    /// Reads the list from its end, because each proxy adds an address there. Everything to the
    /// left of the first address that is not trusted comes from the client and can be a lie.
    /// </summary>
    private ClientAddress? FromHeader(HttpExchange exchange)
    {
        ClientAddress? found = null;
        for (int i = exchange.RequestHeaderCount - 1; i >= 0; i--)
        {
            RequestHeader header = exchange.GetRequestHeader(i);
            if (!Ascii.EqualsIgnoreCase(header.Name, settings.Header))
            {
                continue;
            }

            ReadOnlySpan<byte> rest = header.Value;
            while (!rest.IsEmpty)
            {
                int comma = rest.LastIndexOf((byte)',');
                ReadOnlySpan<byte> text = HttpSyntax.TrimWhitespace(rest[(comma + 1)..]);
                rest = comma < 0 ? default : rest[..comma];
                if (text.IsEmpty)
                {
                    continue;
                }

                if (!ClientAddress.TryParse(text, out ClientAddress address))
                {
                    return found;
                }

                found = address;
                if (!settings.IsRecursive || !RealIpSettings.Contains(settings.Trusted, address))
                {
                    return found;
                }
            }
        }

        return found;
    }
}
