using NETWebServer.Core;
using NETWebServer.Protocols.Http1;
using NETWebServer.Protocols.Http2;
using NETWebServer.Protocols.Http3;

namespace NETWebServer.Http.Server;

/// <summary>Writes header lines in the form of one protocol.</summary>
internal interface IFieldEncoder
{
    static abstract void WriteStatus(ref ByteWriter writer, int status);

    static abstract void Write(ref ByteWriter writer, scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value, bool isSecret = false);
}

internal readonly struct HpackFields : IFieldEncoder
{
    public static void WriteStatus(ref ByteWriter writer, int status) => HpackEncoder.WriteStatus(ref writer, status);

    public static void Write(ref ByteWriter writer, scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value, bool isSecret) =>
        HpackEncoder.Write(ref writer, name, value, isSecret);
}

internal readonly struct QpackFields : IFieldEncoder
{
    public static void WriteStatus(ref ByteWriter writer, int status) => QpackEncoder.WriteStatus(ref writer, status);

    public static void Write(ref ByteWriter writer, scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value, bool isSecret) =>
        QpackEncoder.Write(ref writer, name, value, isSecret);
}

/// <summary>The headers of a response in HTTP/2 and HTTP/3.</summary>
internal static class ResponseFields
{
    public static void WriteHead<TEncoder>(ref ByteWriter writer, HttpExchange exchange, Http1Endpoint endpoint)
        where TEncoder : IFieldEncoder
    {
        TEncoder.WriteStatus(ref writer, exchange.Status);
        LocationSettings location = exchange.Location ?? exchange.Server.Root;
        if (location.ServerTokens != ServerTokens.None)
        {
            ReadOnlySpan<byte> line = location.ServerTokens == ServerTokens.On ? endpoint.ServerHeader : "Server: NETWebServer\r\n"u8;
            TEncoder.Write(ref writer, "server"u8, line[8..^2]);
        }

        if (exchange.Date is { } made)
        {
            Span<byte> date = stackalloc byte[HttpDate.Length];
            HttpDate.Write(date, made);
            TEncoder.Write(ref writer, "date"u8, date);
        }
        else
        {
            TEncoder.Write(ref writer, "date"u8, endpoint.Date.Bytes[6..^2]);
        }

        if (!exchange.ContentType.IsEmpty)
        {
            TEncoder.Write(ref writer, "content-type"u8, exchange.ContentType.Span);
        }

        if (exchange.ContentLength is { } length && exchange.Status is not (204 or 304))
        {
            Span<byte> digits = stackalloc byte[20];
            var number = new ByteWriter(digits);
            number.Append(length);
            TEncoder.Write(ref writer, "content-length"u8, number.Written);
        }

        WriteLines<TEncoder>(ref writer, exchange.ResponseHeaders);
    }

    public static void WriteLines<TEncoder>(ref ByteWriter writer, ReadOnlySpan<byte> rest)
        where TEncoder : IFieldEncoder
    {
        while (!rest.IsEmpty)
        {
            int end = rest.IndexOf("\r\n"u8);
            int colon = rest.IndexOf((byte)':');
            ReadOnlySpan<byte> name = rest[..colon];
            ReadOnlySpan<byte> value = HttpSyntax.TrimWhitespace(rest[(colon + 1)..end]);
            if (!HeaderRules.IsForbidden(name, value))
            {
                TEncoder.Write(ref writer, name, value, isSecret: System.Text.Ascii.EqualsIgnoreCase(name, "set-cookie"u8));
            }

            rest = rest[(end + 2)..];
        }
    }
}
