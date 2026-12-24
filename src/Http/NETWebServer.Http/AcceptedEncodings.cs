using System.Buffers.Text;
using System.Text;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http;

/// <summary>Which compressed forms a client understands.</summary>
public readonly record struct AcceptedEncodings(bool Gzip, bool Brotli)
{
    public static AcceptedEncodings Of(HttpExchange exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        return exchange.TryGetHeader(KnownHeader.AcceptEncoding, out ReadOnlySpan<byte> value) ? Parse(value) : default;
    }

    public static AcceptedEncodings Parse(ReadOnlySpan<byte> value)
    {
        bool? gzip = null;
        bool? brotli = null;
        bool? any = null;
        foreach (Range part in value.Split((byte)','))
        {
            ReadOnlySpan<byte> item = value[part];
            int semicolon = item.IndexOf((byte)';');
            ReadOnlySpan<byte> name = HttpSyntax.TrimWhitespace(semicolon < 0 ? item : item[..semicolon]);
            bool wanted = semicolon < 0 || !IsZero(HttpSyntax.TrimWhitespace(item[(semicolon + 1)..]));
            if (Ascii.EqualsIgnoreCase(name, "gzip"u8) || Ascii.EqualsIgnoreCase(name, "x-gzip"u8))
            {
                gzip = wanted;
            }
            else if (Ascii.EqualsIgnoreCase(name, "br"u8))
            {
                brotli = wanted;
            }
            else if (name.SequenceEqual("*"u8))
            {
                any = wanted;
            }
        }

        return new AcceptedEncodings(gzip ?? any ?? false, brotli ?? any ?? false);
    }

    /// <summary>Whether the parameter is <c>q=0</c>, or something that cannot be understood.</summary>
    private static bool IsZero(ReadOnlySpan<byte> parameter)
    {
        if (parameter.Length < 3 || (parameter[0] | 0x20) != 'q' || parameter[1] != '=')
        {
            return true;
        }

        return !Utf8Parser.TryParse(parameter[2..], out decimal quality, out int used) || used != parameter.Length - 2 || quality is <= 0 or > 1;
    }
}
