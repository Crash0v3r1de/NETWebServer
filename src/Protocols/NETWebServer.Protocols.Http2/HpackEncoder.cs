using System.Buffers;
using NETWebServer.Core;

namespace NETWebServer.Protocols.Http2;

/// <summary>Writes header lines. It uses only the fixed table, so it has no state.</summary>
public static class HpackEncoder
{
    /// <summary>The most bytes one line takes besides its name and value.</summary>
    public const int MaxOverhead = 12;

    /// <summary>Entries 8 to 14 of the fixed table have the common status codes.</summary>
    public static void WriteStatus(ref ByteWriter writer, int status)
    {
        int index = status switch { 200 => 8, 204 => 9, 206 => 10, 304 => 11, 400 => 12, 404 => 13, 500 => 14, _ => 0 };
        if (index != 0)
        {
            writer.Append((byte)(0x80 | index));
            return;
        }

        Span<byte> digits = [(byte)('0' + status / 100 % 10), (byte)('0' + status / 10 % 10), (byte)('0' + status % 10)];
        writer.Append(8);
        WriteString(ref writer, digits);
    }

    /// <summary>Writes one line. The name is written in lower case, as HTTP/2 demands.</summary>
    /// <param name="writer">Where to write. The caller checks whether it was large enough.</param>
    /// <param name="name">A valid header name, or a pseudo header.</param>
    /// <param name="value">A valid value.</param>
    /// <param name="isSecret">Asks everyone on the way never to store the value in a table, where it could be guessed.</param>
    public static void Write(ref ByteWriter writer, scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value, bool isSecret = false)
    {
        byte form = isSecret ? (byte)0x10 : (byte)0;
        int index = StaticTable.Find(name);
        if (index != 0)
        {
            if (!isSecret && !value.IsEmpty && FindValue(name, value, index) is int exact and not 0)
            {
                writer.Append((byte)(0x80 | exact));
                return;
            }

            WriteInteger(ref writer, form, 4, index);
        }
        else
        {
            writer.Append(form);
            WriteName(ref writer, name);
        }

        WriteString(ref writer, value);
    }

    private static int FindValue(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value, int index)
    {
        for (; index <= StaticTable.Count && System.Text.Ascii.EqualsIgnoreCase(StaticTable.Name(index), name); index++)
        {
            if (StaticTable.Value(index).SequenceEqual(value))
            {
                return index;
            }
        }

        return 0;
    }

    private static void WriteName(ref ByteWriter writer, scoped ReadOnlySpan<byte> name)
    {
        if (name.Length <= 128)
        {
            Span<byte> lower = stackalloc byte[128];
            _ = System.Text.Ascii.ToLower(name, lower, out int length);
            WriteString(ref writer, lower[..length]);
            return;
        }

        byte[] rented = ArrayPool<byte>.Shared.Rent(name.Length);
        _ = System.Text.Ascii.ToLower(name, rented, out int written);
        WriteString(ref writer, rented.AsSpan(0, written));
        ArrayPool<byte>.Shared.Return(rented);
    }

    private static void WriteString(ref ByteWriter writer, scoped ReadOnlySpan<byte> value)
    {
        int compressed = Huffman.EncodedLength(value);
        if (compressed >= value.Length)
        {
            WriteInteger(ref writer, 0, 7, value.Length);
            writer.Append(value);
            return;
        }

        WriteInteger(ref writer, 0x80, 7, compressed);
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
