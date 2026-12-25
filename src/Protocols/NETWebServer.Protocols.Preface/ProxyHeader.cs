using System.Buffers.Binary;
using System.Globalization;

namespace NETWebServer.Protocols.Preface;

public enum ProxyHeaderStatus
{
    NeedMore,

    /// <summary>The header is complete and names both ends.</summary>
    Done,

    /// <summary>The header is complete and says that the connection is the load balancer's own, for example a health check.</summary>
    Local,

    /// <summary>It is not a valid header.</summary>
    Error,
}

/// <summary>One end of the original connection. IPv4 addresses are in their IPv6 form.</summary>
public readonly record struct ProxyEnd(UInt128 Address, ushort Port);

/// <summary>The PROXY protocol of HAProxy, versions 1 and 2.</summary>
public static class ProxyHeader
{
    /// <summary>A longer header is refused.</summary>
    public const int MaxBytes = V2HeadBytes + 520;

    private const int V1MaxBytes = 107;
    private const int V2HeadBytes = 16;

    private static ReadOnlySpan<byte> V2Signature => "\r\n\r\n\0\r\nQUIT\n"u8;

    /// <param name="buffer">Everything received so far.</param>
    /// <param name="consumed">The length of the header when it is complete.</param>
    /// <param name="source">The original client.</param>
    /// <param name="destination">The address the client connected to.</param>
    public static ProxyHeaderStatus Parse(ReadOnlySpan<byte> buffer, out int consumed, out ProxyEnd source, out ProxyEnd destination)
    {
        consumed = 0;
        source = default;
        destination = default;
        if (V2Signature.StartsWith(buffer[..Math.Min(buffer.Length, V2Signature.Length)]))
        {
            return ParseV2(buffer, out consumed, out source, out destination);
        }

        return "PROXY "u8.StartsWith(buffer[..Math.Min(buffer.Length, 6)])
            ? ParseV1(buffer, out consumed, out source, out destination)
            : ProxyHeaderStatus.Error;
    }

    private static ProxyHeaderStatus ParseV2(ReadOnlySpan<byte> buffer, out int consumed, out ProxyEnd source, out ProxyEnd destination)
    {
        consumed = 0;
        source = default;
        destination = default;
        if (buffer.Length < V2HeadBytes)
        {
            return ProxyHeaderStatus.NeedMore;
        }

        int command = buffer[12];
        int length = BinaryPrimitives.ReadUInt16BigEndian(buffer[14..]);
        if (command is not (0x20 or 0x21) || V2HeadBytes + length > MaxBytes)
        {
            return ProxyHeaderStatus.Error;
        }

        if (buffer.Length < V2HeadBytes + length)
        {
            return ProxyHeaderStatus.NeedMore;
        }

        ReadOnlySpan<byte> data = buffer.Slice(V2HeadBytes, length);
        consumed = V2HeadBytes + length;
        if (command == 0x20)
        {
            return ProxyHeaderStatus.Local;
        }

        switch (buffer[13])
        {
            case 0x11 when length >= 12:
                source = new ProxyEnd(FromIPv4(data), BinaryPrimitives.ReadUInt16BigEndian(data[8..]));
                destination = new ProxyEnd(FromIPv4(data[4..]), BinaryPrimitives.ReadUInt16BigEndian(data[10..]));
                return ProxyHeaderStatus.Done;

            case 0x21 when length >= 36:
                source = new ProxyEnd(BinaryPrimitives.ReadUInt128BigEndian(data), BinaryPrimitives.ReadUInt16BigEndian(data[32..]));
                destination = new ProxyEnd(BinaryPrimitives.ReadUInt128BigEndian(data[16..]), BinaryPrimitives.ReadUInt16BigEndian(data[34..]));
                return ProxyHeaderStatus.Done;

            case 0x00:
                // The specification asks for the real addresses of the connection to be used.
                return ProxyHeaderStatus.Local;

            default:
                return ProxyHeaderStatus.Error;
        }
    }

    private static ProxyHeaderStatus ParseV1(ReadOnlySpan<byte> buffer, out int consumed, out ProxyEnd source, out ProxyEnd destination)
    {
        consumed = 0;
        source = default;
        destination = default;
        ReadOnlySpan<byte> start = buffer[..Math.Min(buffer.Length, V1MaxBytes)];
        int feed = start.IndexOf((byte)'\n');
        if (feed < 0)
        {
            return start.Length == V1MaxBytes ? ProxyHeaderStatus.Error : ProxyHeaderStatus.NeedMore;
        }

        ReadOnlySpan<byte> line = start[..feed];
        if (!line.EndsWith("\r"u8))
        {
            return ProxyHeaderStatus.Error;
        }

        line = line[6..^1];
        consumed = feed + 1;
        if (line.SequenceEqual("UNKNOWN"u8) || line.StartsWith("UNKNOWN "u8))
        {
            return ProxyHeaderStatus.Local;
        }

        // PROXY TCP4 192.0.2.1 198.51.100.1 56324 443, with exactly one space between the parts.
        Span<Range> parts = stackalloc Range[5];
        int count = 0;
        foreach (Range part in line.Split((byte)' '))
        {
            if (count == parts.Length)
            {
                return ProxyHeaderStatus.Error;
            }

            parts[count++] = part;
        }

        if (count < parts.Length)
        {
            return ProxyHeaderStatus.Error;
        }

        bool isIPv4 = line[parts[0]].SequenceEqual("TCP4"u8);
        return (isIPv4 || line[parts[0]].SequenceEqual("TCP6"u8))
            && TryParseEnd(line[parts[1]], line[parts[3]], isIPv4, out source)
            && TryParseEnd(line[parts[2]], line[parts[4]], isIPv4, out destination)
            ? ProxyHeaderStatus.Done
            : ProxyHeaderStatus.Error;
    }

    private static bool TryParseEnd(ReadOnlySpan<byte> address, ReadOnlySpan<byte> port, bool isIPv4, out ProxyEnd end)
    {
        end = default;
        bool hasLeadingZero = port.Length > 1 && port[0] == '0';
        if (hasLeadingZero || !ushort.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out ushort number)
            || !(isIPv4 ? TryParseIPv4(address, out UInt128 value) : TryParseIPv6(address, out value)))
        {
            return false;
        }

        end = new ProxyEnd(value, number);
        return true;
    }

    private static bool TryParseIPv4(ReadOnlySpan<byte> text, out UInt128 value)
    {
        value = 0;
        uint result = 0;
        int parts = 0;
        foreach (Range part in text.Split((byte)'.'))
        {
            ReadOnlySpan<byte> number = text[part];

            // A leading zero means an octal number to some programs.
            if (++parts > 4 || number.Length is 0 or > 3 || (number.Length > 1 && number[0] == '0')
                || !byte.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out byte b))
            {
                return false;
            }

            result = (result << 8) | b;
        }

        value = ((UInt128)0xFFFF << 32) | result;
        return parts == 4;
    }

    private static bool TryParseIPv6(ReadOnlySpan<byte> text, out UInt128 value)
    {
        value = 0;
        if (text.Length is < 2 or > 45)
        {
            return false;
        }

        int gap = text.IndexOf("::"u8);
        ReadOnlySpan<byte> left = gap < 0 ? text : text[..gap];
        ReadOnlySpan<byte> right = gap < 0 ? default : text[(gap + 2)..];
        if (!TryParseGroups(left, isEnd: gap < 0, out UInt128 high, out int leftGroups)
            || !TryParseGroups(right, isEnd: true, out UInt128 low, out int rightGroups)
            || (gap < 0 ? leftGroups != 8 : leftGroups + rightGroups > 7))
        {
            return false;
        }

        value = gap < 0 ? high : leftGroups == 0 ? low : (high << (16 * (8 - leftGroups))) | low;
        return true;
    }

    private static bool TryParseGroups(ReadOnlySpan<byte> text, bool isEnd, out UInt128 value, out int groups)
    {
        value = 0;
        groups = 0;
        if (text.IsEmpty)
        {
            return true;
        }

        foreach (Range part in text.Split((byte)':'))
        {
            ReadOnlySpan<byte> group = text[part];
            if (isEnd && part.End.Value == text.Length && group.Contains((byte)'.'))
            {
                if (!TryParseIPv4(group, out UInt128 v4))
                {
                    return false;
                }

                value = (value << 32) | (uint)v4;
                groups += 2;
            }
            else if (group.Length is 0 or > 4 || !ushort.TryParse(group, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort number))
            {
                return false;
            }
            else
            {
                value = (value << 16) | number;
                groups++;
            }

            if (groups > 8)
            {
                return false;
            }
        }

        return true;
    }

    private static UInt128 FromIPv4(ReadOnlySpan<byte> address) => ((UInt128)0xFFFF << 32) | BinaryPrimitives.ReadUInt32BigEndian(address);
}
