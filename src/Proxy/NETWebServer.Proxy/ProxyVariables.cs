using System.Text;
using NETWebServer.Cache;
using NETWebServer.Core;
using NETWebServer.Http;

namespace NETWebServer.Proxy;

/// <summary>The <c>$proxy_*</c> and <c>$upstream_*</c> variables.</summary>
internal static class ProxyVariables
{
    /// <summary>The variables that show one response header each.</summary>
    public const string HeaderFamily = "upstream_http_";

    public const string TrailerFamily = "upstream_trailer_";

    private static readonly byte[][] CacheStatusNames = [.. Enum.GetNames<CacheStatus>().Select(n => Encoding.ASCII.GetBytes(n.ToUpperInvariant()))];

    private delegate bool AttemptValue(in Attempt attempt, ref ByteWriter writer);

    public static void Define(HttpVariables variables)
    {
        variables.Define("proxy_host", static (e, ref w) =>
        {
            if (Of(e)?.Target is not { } target)
            {
                return false;
            }

            w.Append(target.Authority);
            return true;
        });
        variables.Define("proxy_port", static (e, ref w) =>
        {
            if (Of(e)?.Target is not { SocketPath: null } target)
            {
                return false;
            }

            w.Append(target.Port < 0 ? target.DefaultPort : target.Port);
            return true;
        });
        variables.Define("proxy_add_x_forwarded_for", static (e, ref w) =>
        {
            WriteForwardedFor(e, ref w);
            return true;
        });
        Add(variables, "upstream_addr", static (in a, ref w) =>
        {
            w.Append(a.Address.Span);
            return true;
        });
        Add(variables, "upstream_status", static (in a, ref w) => Number(a.Status == 0 ? -1 : a.Status, ref w));
        Add(variables, "upstream_connect_time", static (in a, ref w) => Seconds(a.ConnectMs, ref w));
        Add(variables, "upstream_header_time", static (in a, ref w) => Seconds(a.HeadMs, ref w));
        Add(variables, "upstream_response_time", static (in a, ref w) => Seconds(a.ResponseMs, ref w));
        Add(variables, "upstream_response_length", static (in a, ref w) => Number(a.BodyBytes, ref w));
        Add(variables, "upstream_bytes_received", static (in a, ref w) => Number(a.BytesReceived, ref w));
        Add(variables, "upstream_bytes_sent", static (in a, ref w) => Number(a.BytesSent, ref w));
        variables.Define("upstream_sticky_status", static (e, ref w) =>
        {
            ReadOnlySpan<byte> status = Of(e) is { } request ? request.StickyStatus.Span : default;
            w.Append(status);
            return !status.IsEmpty;
        });
        variables.Define("upstream_cache_status", static (e, ref w) =>
        {
            CacheStatus status = Of(e)?.CacheStatus ?? CacheStatus.None;
            if (status == CacheStatus.None)
            {
                return false;
            }

            w.Append(CacheStatusNames[(int)status]);
            return true;
        });
        variables.DefineFamily(HeaderFamily, static name =>
        {
            byte[] header = Encoding.ASCII.GetBytes(name.Replace('_', '-'));
            return (e, ref w) => Header(Of(e)?.SavedHeaders, header, ref w);
        });
        variables.DefineFamily(TrailerFamily, static name =>
        {
            byte[] header = Encoding.ASCII.GetBytes(name.Replace('_', '-'));
            return (e, ref w) => Header(Of(e)?.SavedTrailers, header, ref w);
        });
    }

    /// <summary>
    /// The client's address for the next server. Only a trusted proxy may put others in front of
    /// it, because clients can send this header as well.
    /// </summary>
    public static void WriteForwardedFor(HttpExchange exchange, ref ByteWriter writer)
    {
        if (exchange.IsPeerTrusted)
        {
            bool found = false;
            for (int i = 0; i < exchange.RequestHeaderCount; i++)
            {
                RequestHeader header = exchange.GetRequestHeader(i);
                if (!header.Value.IsEmpty && Ascii.EqualsIgnoreCase(header.Name, "x-forwarded-for"u8))
                {
                    writer.Append(header.Value);
                    writer.Append(", "u8);
                    found = true;
                }
            }

            if (!found && exchange.Client.Address != exchange.Peer.Address)
            {
                // It told us in another way, for example with the PROXY protocol.
                exchange.Client.AppendAddress(ref writer);
                writer.Append(", "u8);
            }
        }

        exchange.Peer.AppendAddress(ref writer);
    }

    private static ProxyRequest? Of(HttpExchange exchange) => exchange.ProxyState as ProxyRequest;

    private static void Add(HttpVariables variables, string name, AttemptValue value) =>
        variables.Define(name, (e, ref w) =>
        {
            ReadOnlySpan<Attempt> attempts = Of(e) is { } request ? request.Attempts : default;
            for (int i = 0; i < attempts.Length; i++)
            {
                w.Append(i == 0 ? default : ", "u8);
                if (!value(attempts[i], ref w))
                {
                    w.Append((byte)'-');
                }
            }

            return !attempts.IsEmpty;
        });

    private static bool Number(long value, ref ByteWriter writer)
    {
        if (value < 0)
        {
            return false;
        }

        writer.Append(value);
        return true;
    }

    private static bool Seconds(long milliseconds, ref ByteWriter writer)
    {
        if (milliseconds < 0)
        {
            return false;
        }

        writer.AppendSeconds(milliseconds);
        return true;
    }

    private static bool Header(ReadOnlySpan<byte> rest, byte[] name, ref ByteWriter writer)
    {
        bool found = false;
        while (rest.IndexOf((byte)'\n') is > 0 and int end)
        {
            ReadOnlySpan<byte> line = rest[..end].TrimEnd((byte)'\r');
            rest = rest[(end + 1)..];
            if (line.Length > name.Length && line[name.Length] == ':' && Ascii.EqualsIgnoreCase(line[..name.Length], name))
            {
                writer.Append(found ? ", "u8 : default);
                writer.Append(Protocols.Http1.HttpSyntax.TrimWhitespace(line[(name.Length + 1)..]));
                found = true;
            }
        }

        return found;
    }
}
