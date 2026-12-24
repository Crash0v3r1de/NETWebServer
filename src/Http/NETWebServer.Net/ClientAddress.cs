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
