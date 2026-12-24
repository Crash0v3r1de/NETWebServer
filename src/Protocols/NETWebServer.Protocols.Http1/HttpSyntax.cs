using System.Buffers;

namespace NETWebServer.Protocols.Http1;

/// <summary>The character rules of RFC 9110 and 9112, in their strictest reading.</summary>
public static class HttpSyntax
{
    private static readonly SearchValues<byte> TokenBytes = SearchValues.Create(
        "!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"u8);

    // Visible characters, space, tab and bytes above 127. Never CR, LF, NUL or other control characters.
    private static readonly SearchValues<byte> FieldValueBytes = SearchValues.Create(
        [(byte)'\t', .. Enumerable.Range(0x20, 0x7F - 0x20).Select(b => (byte)b), .. Enumerable.Range(0x80, 0x80).Select(b => (byte)b)]);

    // Visible ASCII without '#': a fragment is never sent to a server.
    private static readonly SearchValues<byte> TargetBytes = SearchValues.Create(
        [.. Enumerable.Range(0x21, 0x7F - 0x21).Where(b => b != '#').Select(b => (byte)b)]);

    private static readonly SearchValues<byte> HostNameBytes = SearchValues.Create(
        "-._0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"u8);

    private static readonly SearchValues<byte> Ipv6Bytes = SearchValues.Create("0123456789ABCDEFabcdef:."u8);

    public static bool IsToken(ReadOnlySpan<byte> value) => !value.IsEmpty && !value.ContainsAnyExcept(TokenBytes);

    public static bool IsTokenByte(byte value) => TokenBytes.Contains(value);

    public static bool IsFieldValue(ReadOnlySpan<byte> value) => !value.ContainsAnyExcept(FieldValueBytes);

    public static bool IsFieldValueByte(byte value) => FieldValueBytes.Contains(value);

    public static bool IsTarget(ReadOnlySpan<byte> value) => !value.IsEmpty && !value.ContainsAnyExcept(TargetBytes);

    /// <summary>Accepts <c>name</c>, <c>name:port</c>, <c>1.2.3.4</c> and <c>[v6]:port</c>. User information is refused.</summary>
    public static bool IsHost(ReadOnlySpan<byte> value)
    {
        int end;
        if (value.IsEmpty || value.Length > 255 + 6)
        {
            return false;
        }

        if (value[0] == '[')
        {
            end = value.IndexOf((byte)']') + 1;
            if (end < 4 || value[1..(end - 1)].ContainsAnyExcept(Ipv6Bytes) || value[1..(end - 1)].Count((byte)':') < 2)
            {
                return false;
            }
        }
        else
        {
            end = value.IndexOf((byte)':');
            end = end < 0 ? value.Length : end;
            ReadOnlySpan<byte> name = value[..end];
            if (name.IsEmpty || name[0] == '.' || name.ContainsAnyExcept(HostNameBytes) || name.IndexOf(".."u8) >= 0)
            {
                return false;
            }
        }

        ReadOnlySpan<byte> port = value[end..];
        return port.IsEmpty || (port[0] == ':' && IsPort(port[1..]));
    }

    public static ReadOnlySpan<byte> TrimWhitespace(ReadOnlySpan<byte> value) => value.Trim(" \t"u8);

    /// <summary>Digits only: no sign, no spaces, no list, and no overflow.</summary>
    public static bool TryParseLength(ReadOnlySpan<byte> value, out long length)
    {
        length = 0;
        if (value.IsEmpty || value.Length > 18)
        {
            return false;
        }

        foreach (byte b in value)
        {
            if (!char.IsAsciiDigit((char)b))
            {
                return false;
            }

            length = length * 10 + (b - '0');
        }

        return true;
    }

    private static bool IsPort(ReadOnlySpan<byte> value) =>
        value.Length <= 5 && TryParseLength(value, out long port) && port is > 0 and <= 65535;
}
