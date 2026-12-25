using System.Text;

namespace NETWebServer.Http;

/// <summary>
/// Tells clients that came over TLS and TCP that HTTP/3 is available. Without this header hardly any
/// client tries it (RFC 7838).
/// </summary>
internal sealed class Http3Advertisement(int port) : IHeadFilter
{
    private readonly byte[] _value = Encoding.ASCII.GetBytes($"h3=\":{port}\"; ma=86400");

    public void OnHead(HttpExchange exchange)
    {
        // A server behind a proxy, or an add_header line, may know better.
        if (exchange.Tls is Net.Tls.TlsTransport && !exchange.TryGetResponseHeader("Alt-Svc"u8, out _))
        {
            exchange.AddHeader("Alt-Svc"u8, _value);
        }
    }
}
