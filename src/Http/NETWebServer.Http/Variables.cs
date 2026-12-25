using System.Collections.Frozen;
using System.Net;
using System.Security.Authentication;
using System.Text;
using NETWebServer.Core;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http;

/// <summary>Writes a variable's value. Returns false if it has none for this request.</summary>
public delegate bool VariableGetter(HttpExchange exchange, ref ByteWriter writer);

/// <summary>The <c>$name</c> variables, looked up by name once when the configuration loads.</summary>
public static class Variables
{
    private static readonly string Version = typeof(Variables).Assembly.GetName().Version!.ToString(3);

    private static readonly FrozenDictionary<string, VariableGetter> Known = new Dictionary<string, VariableGetter>
    {
        ["remote_addr"] = static (e, ref w) =>
        {
            e.Client.AppendAddress(ref w);
            return true;
        },
        ["binary_remote_addr"] = static (e, ref w) =>
        {
            // For IPv6 only the /64 network, because one client controls all addresses in it.
            Span<byte> address = stackalloc byte[16];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt128BigEndian(address, e.Client.LimitKey);
            return Bytes(e.Client.IsIPv4 ? address[12..] : address[..8], ref w);
        },
        ["realip_remote_addr"] = static (e, ref w) =>
        {
            e.Peer.AppendAddress(ref w);
            return true;
        },
        ["realip_remote_port"] = static (e, ref w) => Number(e.Peer.Port, ref w),
        ["proxy_protocol_addr"] = static (e, ref w) =>
        {
            e.Preface?.Source.AppendAddress(ref w);
            return e.Preface is not null;
        },
        ["proxy_protocol_port"] = static (e, ref w) => e.Preface is not null && Number(e.Preface.Source.Port, ref w),
        ["proxy_protocol_server_addr"] = static (e, ref w) =>
        {
            e.Preface?.Destination.AppendAddress(ref w);
            return e.Preface is not null;
        },
        ["proxy_protocol_server_port"] = static (e, ref w) => e.Preface is not null && Number(e.Preface.Destination.Port, ref w),
        ["remote_port"] = static (e, ref w) => Number(e.Client.Port, ref w),
        ["server_addr"] = static (e, ref w) =>
        {
            e.Local.AppendAddress(ref w);
            return true;
        },
        ["server_port"] = static (e, ref w) => Number(e.Local.Port, ref w),
        ["server_name"] = static (e, ref w) => Text(e.Server.Name, ref w),
        ["server_protocol"] = static (e, ref w) => Bytes(e.Protocol, ref w),
        ["http2"] = static (e, ref w) => e.Protocol.SequenceEqual("HTTP/2.0"u8) && Bytes("h2"u8, ref w),
        ["http3"] = static (e, ref w) => e.Protocol.SequenceEqual("HTTP/3.0"u8) && Bytes("h3"u8, ref w),
        ["scheme"] = static (e, ref w) => Bytes(e.IsSecure ? "https"u8 : "http"u8, ref w),
        ["host"] = static (e, ref w) => Bytes(e.Host, ref w),
        ["request"] = static (e, ref w) =>
        {
            if (e.MethodName.IsEmpty)
            {
                // Refused or unfinished. What was sent is evidence, so it is logged as it came.
                return Bytes(e.RawRequestLine, ref w);
            }

            w.Append(e.MethodName);
            w.Append((byte)' ');
            w.Append(e.RawTarget);
            w.Append((byte)' ');
            w.Append(e.Protocol);
            return true;
        },
        ["request_method"] = static (e, ref w) => Bytes(e.ClientMethodName, ref w),
        ["request_uri"] = static (e, ref w) => Bytes(e.RawTarget, ref w),
        ["uri"] = static (e, ref w) => Bytes(e.Path, ref w),
        ["document_uri"] = static (e, ref w) => Bytes(e.Path, ref w),
        ["args"] = static (e, ref w) => Bytes(e.Query, ref w),
        ["query_string"] = static (e, ref w) => Bytes(e.Query, ref w),
        ["is_args"] = static (e, ref w) => e.Query.IsEmpty || Bytes("?"u8, ref w),
        ["request_length"] = static (e, ref w) => Number(e.RequestLength, ref w),
        ["request_time"] = static (e, ref w) =>
        {
            w.AppendSeconds((long)e.Elapsed.TotalMilliseconds);
            return true;
        },
        ["request_id"] = static (e, ref w) =>
        {
            w.AppendFormatted(e.RequestId, "x32");
            return true;
        },
        ["content_length"] = static (e, ref w) => Header(e, KnownHeader.ContentLength, ref w),
        ["content_type"] = static (e, ref w) => Header(e, KnownHeader.ContentType, ref w),
        ["status"] = static (e, ref w) =>
        {
            w.AppendPadded(e.Status, 3);
            return true;
        },
        ["request_completion"] = static (e, ref w) => Bytes(e.IsComplete ? "OK"u8 : default, ref w),
        ["body_bytes_sent"] = static (e, ref w) => Number(e.BodyBytesSent, ref w),
        ["bytes_sent"] = static (e, ref w) => Number(e.BytesSent, ref w),
        ["connection"] = static (e, ref w) => Number(e.ConnectionId, ref w),
        ["connection_requests"] = static (e, ref w) => Number(e.ConnectionRequests, ref w),
        ["pipe"] = static (e, ref w) => Bytes(e.IsPipelined ? "p"u8 : "."u8, ref w),
        ["pid"] = static (_, ref w) => Number(Environment.ProcessId, ref w),
        ["msec"] = static (_, ref w) =>
        {
            w.AppendSeconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            return true;
        },
        ["time_iso8601"] = static (_, ref w) =>
        {
            w.AppendFormatted(DateTimeOffset.Now, "yyyy-MM-ddTHH:mm:sszzz");
            return true;
        },
        ["time_local"] = static (_, ref w) =>
        {
            DateTimeOffset now = DateTimeOffset.Now;
            w.AppendFormatted(now, "dd/MMM/yyyy:HH:mm:ss ");
            int offset = (int)now.Offset.TotalMinutes;
            w.Append(offset < 0 ? (byte)'-' : (byte)'+');
            w.AppendPadded(Math.Abs(offset) / 60, 2);
            w.AppendPadded(Math.Abs(offset) % 60, 2);
            return true;
        },
        ["hostname"] = HostName(),

        // The parameter files that come with nginx use it. It is the version of this server.
        ["nginx_version"] = static (_, ref w) => Text(Version, ref w),

        ["https"] = static (e, ref w) => e.IsSecure && Bytes("on"u8, ref w),
        ["ssl_protocol"] = static (e, ref w) => e.Tls is not null && Bytes(e.Tls.Protocol == SslProtocols.Tls13 ? "TLSv1.3"u8 : "TLSv1.2"u8, ref w),
        ["ssl_cipher"] = static (e, ref w) => e.Tls is not null && Text(e.Tls.CipherSuite.ToString(), ref w),
        ["ssl_server_name"] = static (e, ref w) => e.Tls?.ServerName is { } name && Text(name, ref w),
        ["ssl_client_verify"] = static (e, ref w) => e.Tls is not null
            && Text(e.Tls.ClientCertificate is null ? "NONE" : e.Tls.ClientProblem is { } problem ? $"FAILED:{problem}" : "SUCCESS", ref w),
        ["ssl_client_s_dn"] = static (e, ref w) => e.Tls?.ClientCertificate is { } c && Text(c.Subject, ref w),
        ["ssl_client_i_dn"] = static (e, ref w) => e.Tls?.ClientCertificate is { } c && Text(c.Issuer, ref w),
        ["ssl_client_serial"] = static (e, ref w) => e.Tls?.ClientCertificate is { } c && Text(c.SerialNumber, ref w),
        ["ssl_client_fingerprint"] = static (e, ref w) => e.Tls?.ClientCertificate is { } c && Text(c.Thumbprint.ToLowerInvariant(), ref w),
        ["ssl_client_escaped_cert"] = static (e, ref w) => e.Tls?.ClientCertificate is { } c && Text(Uri.EscapeDataString(c.ExportCertificatePem()), ref w),

        // Empty until the user is verified. nginx shows what the client claims.
        ["remote_user"] = static (e, ref w) => !e.User.IsEmpty && Bytes(e.User.Span, ref w),
        ["quota_limit"] = static (e, ref w) => e.Quota.Limit > 0 && Number(e.Quota.Limit, ref w),
        ["quota_remaining"] = static (e, ref w) => e.Quota.Limit > 0 && Number(e.Quota.Remaining, ref w),
        ["quota_reset"] = static (e, ref w) => e.Quota.Limit > 0 && Number(e.Quota.ResetSeconds, ref w),
    }.ToFrozenDictionary();

    /// <summary>Finds a variable, including the families <c>http_*</c> and <c>arg_*</c>.</summary>
    public static VariableGetter? Find(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (Known.TryGetValue(name, out VariableGetter? getter))
        {
            return getter;
        }

        if (name.StartsWith("sent_http_", StringComparison.Ordinal) && name.Length > 10)
        {
            byte[] header = Encoding.ASCII.GetBytes(name[10..].Replace('_', '-'));
            return (e, ref w) => e.TryGetResponseHeader(header, out ReadOnlySpan<byte> value) && Bytes(value, ref w);
        }

        if (name.StartsWith("cookie_", StringComparison.Ordinal) && name.Length > 7)
        {
            byte[] cookie = Encoding.ASCII.GetBytes(name[7..]);
            return (e, ref w) => e.TryGetHeader(KnownHeader.Cookie, out ReadOnlySpan<byte> all) && Cookie(all, cookie, ref w);
        }

        if (name.StartsWith("http_", StringComparison.Ordinal) && name.Length > 5)
        {
            byte[] header = Encoding.ASCII.GetBytes(name[5..].Replace('_', '-'));
            return (e, ref w) => e.TryGetHeader(header, out ReadOnlySpan<byte> value) && Bytes(value, ref w);
        }

        if (name.StartsWith("arg_", StringComparison.Ordinal) && name.Length > 4)
        {
            byte[] argument = Encoding.ASCII.GetBytes(name[4..]);
            return (e, ref w) => Argument(e.Query, argument, ref w);
        }

        return null;
    }

    private static bool Text(string value, ref ByteWriter writer)
    {
        writer.Append(value);
        return true;
    }

    private static bool Bytes(scoped ReadOnlySpan<byte> value, ref ByteWriter writer)
    {
        writer.Append(value);
        return true;
    }

    private static bool Number(long value, ref ByteWriter writer)
    {
        writer.Append(value);
        return true;
    }

    private static bool Header(HttpExchange exchange, KnownHeader name, ref ByteWriter writer) =>
        exchange.TryGetHeader(name, out ReadOnlySpan<byte> value) && Bytes(value, ref writer);

    private static bool Argument(ReadOnlySpan<byte> query, ReadOnlySpan<byte> name, ref ByteWriter writer)
    {
        foreach (Range part in query.Split((byte)'&'))
        {
            ReadOnlySpan<byte> pair = query[part];
            int equals = pair.IndexOf((byte)'=');
            if (equals >= 0 && Ascii.EqualsIgnoreCase(pair[..equals], name))
            {
                return Bytes(pair[(equals + 1)..], ref writer);
            }
        }

        return false;
    }

    private static bool Cookie(ReadOnlySpan<byte> header, ReadOnlySpan<byte> name, ref ByteWriter writer)
    {
        foreach (Range part in header.Split((byte)';'))
        {
            ReadOnlySpan<byte> pair = HttpSyntax.TrimWhitespace(header[part]);
            int equals = pair.IndexOf((byte)'=');

            // Cookie names have case, but variable names do not.
            if (equals > 0 && Ascii.EqualsIgnoreCase(pair[..equals], name))
            {
                return Bytes(pair[(equals + 1)..], ref writer);
            }
        }

        return false;
    }

    private static VariableGetter HostName()
    {
        byte[] name = Encoding.UTF8.GetBytes(Dns.GetHostName());
        return (_, ref w) => Bytes(name, ref w);
    }
}
