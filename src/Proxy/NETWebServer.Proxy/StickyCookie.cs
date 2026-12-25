using System.Globalization;
using System.Text;
using NETWebServer.Http;
using NETWebServer.Protocols.Http1;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>A cookie that brings a client back to the same server. Only this server can make its value.</summary>
/// <param name="Name">The name.</param>
/// <param name="Attributes">Everything after the value, such as <c>; Path=/; HttpOnly</c>.</param>
/// <param name="Expires">How long browsers keep it after the last response, or null until they are closed.</param>
/// <param name="AlwaysSecure">Whether browsers must never send it without TLS, even if the client's connection to us has none.</param>
internal sealed record StickyCookie(byte[] Name, string Attributes, TimeSpan? Expires, bool AlwaysSecure)
{
    /// <summary>What the client sent, or nothing. The value has not been checked.</summary>
    public ReadOnlyMemory<byte> Find(HttpExchange exchange)
    {
        for (int i = 0; i < exchange.RequestHeaderCount; i++)
        {
            RequestHeader header = exchange.GetRequestHeader(i);
            if (header.Known != KnownHeader.Cookie)
            {
                continue;
            }

            foreach (Range part in header.Value.Split((byte)';'))
            {
                ReadOnlySpan<byte> pair = HttpSyntax.TrimWhitespace(header.Value[part]);
                if (pair.Length > Name.Length && pair[Name.Length] == '=' && pair[..Name.Length].SequenceEqual(Name))
                {
                    return exchange.Store(pair[(Name.Length + 1)..]);
                }
            }
        }

        return default;
    }

    public void Set(HttpExchange exchange, Peer peer)
    {
        var text = new StringBuilder();
        text.Append(Encoding.ASCII.GetString(Name)).Append('=').Append(Encoding.ASCII.GetString(peer.Token.Span));
        if (Expires is { } time)
        {
            text.Append(CultureInfo.InvariantCulture, $"; Expires={DateTime.UtcNow + time:R}; Max-Age={(long)time.TotalSeconds}");
        }

        text.Append(Attributes);
        if (AlwaysSecure || exchange.IsSecure)
        {
            text.Append("; Secure");
        }

        exchange.AddHeader("Set-Cookie"u8, Encoding.ASCII.GetBytes(text.ToString()));
    }
}
