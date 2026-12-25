using System.Text;

namespace NETWebServer.Protocols.Http1;

/// <summary>The rules for one header line, which are the same for requests and responses.</summary>
internal static class HeaderLine
{
    public static Http1Error Parse(ReadOnlySpan<byte> buffer, ByteRange line, out HeaderField field)
    {
        field = default;
        ReadOnlySpan<byte> text = line.In(buffer);
        if (text[0] is (byte)' ' or (byte)'\t')
        {
            return Http1Error.HeaderLineFolding;
        }

        int colon = text.IndexOf((byte)':');
        if (colon <= 0 || !HttpSyntax.IsToken(text[..colon]))
        {
            // Includes "Name : value". A space there has been used to hide headers from proxies.
            return Http1Error.InvalidHeaderName;
        }

        ReadOnlySpan<byte> raw = text[(colon + 1)..];
        if (!HttpSyntax.IsFieldValue(raw))
        {
            return Http1Error.InvalidHeaderValue;
        }

        ReadOnlySpan<byte> leftTrimmed = raw.TrimStart(" \t"u8);
        ReadOnlySpan<byte> value = leftTrimmed.TrimEnd(" \t"u8);
        int valueStart = line.Start + colon + 1 + (raw.Length - leftTrimmed.Length);
        field = new HeaderField(
            new ByteRange(line.Start, (ushort)colon), new ByteRange((ushort)valueStart, (ushort)value.Length), KnownHeaders.Find(text[..colon]));
        return Http1Error.None;
    }
}

/// <summary>The list in a Connection header.</summary>
internal static class ConnectionOptions
{
    /// <summary>Returns false if the list is not valid. The flags are only ever set, never cleared.</summary>
    public static bool Read(ReadOnlySpan<byte> value, ref bool close, ref bool keepAlive, out bool upgrade)
    {
        upgrade = false;
        foreach (Range part in value.Split((byte)','))
        {
            ReadOnlySpan<byte> option = HttpSyntax.TrimWhitespace(value[part]);
            if (option.IsEmpty)
            {
                // RFC 9110, 5.6.1 requires empty list elements to be ignored.
                continue;
            }

            if (!HttpSyntax.IsToken(option))
            {
                return false;
            }

            close |= Ascii.EqualsIgnoreCase(option, "close"u8);
            keepAlive |= Ascii.EqualsIgnoreCase(option, "keep-alive"u8);
            upgrade |= Ascii.EqualsIgnoreCase(option, "upgrade"u8);
        }

        return true;
    }

    public static bool Contains(ReadOnlySpan<HeaderField> headers, ReadOnlySpan<byte> buffer, ReadOnlySpan<byte> name)
    {
        foreach (ref readonly HeaderField field in headers)
        {
            if (field.Known != KnownHeader.Connection)
            {
                continue;
            }

            ReadOnlySpan<byte> value = field.Value.In(buffer);
            foreach (Range part in value.Split((byte)','))
            {
                if (Ascii.EqualsIgnoreCase(HttpSyntax.TrimWhitespace(value[part]), name))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
