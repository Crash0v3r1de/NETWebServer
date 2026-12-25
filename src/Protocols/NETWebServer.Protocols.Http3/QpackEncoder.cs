using System.Buffers;
using NETWebServer.Core;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Protocols.Http3;

/// <summary>Writes header blocks. It uses only the fixed table, so it has no state.</summary>
public static class QpackEncoder
{
    /// <summary>Starts a block: it needs no entries of a table.</summary>
    public static void Begin(ref ByteWriter writer) => writer.Append([0, 0]);

    public static void WriteStatus(ref ByteWriter writer, int status) =>
        Write(ref writer, ":status"u8, [(byte)('0' + status / 100 % 10), (byte)('0' + status / 10 % 10), (byte)('0' + status % 10)]);

    /// <summary>Writes one line. The name is written in lower case, as HTTP/3 demands.</summary>
    /// <param name="writer">Where to write. The caller checks whether it was large enough.</param>
    /// <param name="name">A valid header name, or a pseudo header.</param>
    /// <param name="value">A valid value.</param>
    /// <param name="isSecret">Asks everyone on the way never to store the value in a table, where it could be guessed.</param>
    public static void Write(ref ByteWriter writer, scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value, bool isSecret = false)
    {
        int index = StaticTable.Find(name, value, out bool isExact);
        if (index >= 0)
        {
            if (isExact && !isSecret)
            {
                WriteInteger(ref writer, 0xC0, 6, index);
                return;
            }

            WriteInteger(ref writer, isSecret ? (byte)0x70 : (byte)0x50, 4, index);
        }
        else
        {
            WriteName(ref writer, name, isSecret ? (byte)0x30 : (byte)0x20);
        }

        WriteString(ref writer, 0, 7, value);
    }

    private static void WriteName(ref ByteWriter writer, scoped ReadOnlySpan<byte> name, byte form)
    {
        byte[]? rented = null;
        Span<byte> lower = name.Length <= 128 ? stackalloc byte[128] : rented = ArrayPool<byte>.Shared.Rent(name.Length);
        _ = System.Text.Ascii.ToLower(name, lower, out int length);
        WriteString(ref writer, form, 3, lower[..length]);
        if (rented is not null)
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void WriteString(ref ByteWriter writer, byte form, int prefixBits, scoped ReadOnlySpan<byte> value)
    {
        int compressed = Huffman.EncodedLength(value);
        if (compressed >= value.Length)
        {
            WriteInteger(ref writer, form, prefixBits, value.Length);
            writer.Append(value);
            return;
        }

        WriteInteger(ref writer, (byte)(form | 1 << prefixBits), prefixBits, compressed);
        if (writer.TryReserve(compressed, out Span<byte> destination))
        {
            Huffman.Encode(value, destination);
        }
    }

    private static void WriteInteger(ref ByteWriter writer, byte form, int prefixBits, int value)
    {
        int limit = (1 << prefixBits) - 1;
        if (value < limit)
        {
            writer.Append((byte)(form | value));
            return;
        }

        writer.Append((byte)(form | limit));
        value -= limit;
        while (value >= 0x80)
        {
            writer.Append((byte)(value & 0x7F | 0x80));
            value >>= 7;
        }

        writer.Append((byte)value);
    }
}
