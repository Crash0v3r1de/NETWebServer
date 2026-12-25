using System.Buffers.Binary;

namespace NETWebServer.Protocols.Http3;

/// <summary>Numbers of one, two, four or eight bytes (RFC 9000, section 16). The first two bits tell the length.</summary>
public static class QuicInteger
{
    public const long Max = (1L << 62) - 1;

    public const int MaxBytes = 8;

    /// <summary>Reads a number. Returns zero if more bytes are needed, and otherwise how many it has.</summary>
    public static int Read(ReadOnlySpan<byte> source, out long value)
    {
        value = 0;
        if (source.IsEmpty)
        {
            return 0;
        }

        int length = 1 << (source[0] >> 6);
        if (source.Length < length)
        {
            return 0;
        }

        value = source[0] & 0x3F;
        for (int i = 1; i < length; i++)
        {
            value = value << 8 | source[i];
        }

        return length;
    }

    public static int Size(long value) => value switch { < 1 << 6 => 1, < 1 << 14 => 2, < 1 << 30 => 4, _ => 8 };

    /// <summary>Writes a number in its shortest form and returns how many bytes it has.</summary>
    public static int Write(Span<byte> destination, long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, Max);
        int length = Size(value);
        switch (length)
        {
            case 1:
                destination[0] = (byte)value;
                break;
            case 2:
                BinaryPrimitives.WriteUInt16BigEndian(destination, (ushort)(value | 0x4000));
                break;
            case 4:
                BinaryPrimitives.WriteUInt32BigEndian(destination, (uint)value | 0x8000_0000);
                break;
            default:
                BinaryPrimitives.WriteUInt64BigEndian(destination, (ulong)value | 0xC000_0000_0000_0000);
                break;
        }

        return length;
    }
}
