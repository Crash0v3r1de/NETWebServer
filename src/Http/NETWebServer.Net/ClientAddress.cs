using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using NETWebServer.Core;

namespace NETWebServer.Net;

/// <summary>An IP address and port in 24 bytes, without the objects behind <see cref="IPEndPoint"/>.</summary>
public readonly record struct ClientAddress(UInt128 Address, ushort Port, bool IsIPv4)
{
    private const ulong MappedPrefix = 0xFFFF;

    /// <summary>What connection limits count: one IPv4 address, or one /64 network, which is what an IPv6 client controls.</summary>
    public UInt128 LimitKey => IsIPv4 ? Address : Address >> 64 << 64;

    public static ClientAddress From(EndPoint? endPoint)
    {
        if (endPoint is not IPEndPoint ip)
        {
            return default;
        }

        Span<byte> bytes = stackalloc byte[16];
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            ip.Address.TryWriteBytes(bytes[12..], out _);
            bytes[10] = 0xFF;
            bytes[11] = 0xFF;
        }
        else
        {
            ip.Address.TryWriteBytes(bytes, out _);
        }

        UInt128 value = BinaryPrimitives.ReadUInt128BigEndian(bytes);

        // A dual-mode listener reports IPv4 clients as ::ffff:a.b.c.d. They are IPv4 clients.
        return new ClientAddress(value, (ushort)ip.Port, value >> 32 == MappedPrefix);
    }

    /// <summary>Reads <c>1.2.3.4</c>, <c>1.2.3.4:80</c>, <c>::1</c> or <c>[::1]:80</c>.</summary>
    public static bool TryParse(ReadOnlySpan<byte> text, out ClientAddress address)
    {
        address = default;
        ushort port = 0;
        ReadOnlySpan<byte> host = text;
        int colon = text.LastIndexOf((byte)':');
        bool isIPv6 = text.StartsWith("["u8) || text.IndexOf((byte)':') != colon;
        if (text.StartsWith("["u8))
        {
            int end = text.IndexOf((byte)']');
            if (end < 0 || (end + 1 < text.Length && (text[end + 1] != ':' || !TryParsePort(text[(end + 2)..], out port))))
            {
                return false;
            }

            host = text[1..end];
        }
        else if (!isIPv6 && colon >= 0)
        {
            if (!TryParsePort(text[(colon + 1)..], out port))
            {
                return false;
            }

            host = text[..colon];
        }

        // Four parts are required: .NET would read "10.1" as 10.0.0.1. A scope makes no sense here.
        if (host.Length > 45 || host.Contains((byte)'%') || (!isIPv6 && host.Count((byte)'.') != 3)
            || !IPAddress.TryParse(host, out IPAddress? ip) || (ip.AddressFamily == AddressFamily.InterNetworkV6) != isIPv6)
        {
            return false;
        }

        address = From(new IPEndPoint(ip, port));
        return true;
    }

    /// <summary>An address in its IPv6 form, for IPv4 as <c>::ffff:a.b.c.d</c>.</summary>
    public static ClientAddress From(UInt128 address, ushort port) => new(address, port, address >> 32 == MappedPrefix);

    private static bool TryParsePort(ReadOnlySpan<byte> text, out ushort port) =>
        ushort.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port);

    public IPAddress ToIPAddress()
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt128BigEndian(bytes, Address);
        return new IPAddress(IsIPv4 ? bytes[12..] : bytes);
    }

    public void AppendAddress(ref ByteWriter writer)
    {
        if (!IsIPv4)
        {
            writer.AppendFormatted(ToIPAddress());
            return;
        }

        uint v4 = (uint)Address;
        for (int shift = 24; shift >= 0; shift -= 8)
        {
            writer.Append((v4 >> shift) & 255);
            if (shift > 0)
            {
                writer.Append((byte)'.');
            }
        }
    }

    public override string ToString() => new IPEndPoint(ToIPAddress(), Port).ToString();
}
