using System.Buffers;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Protocols.Http3;

/// <summary>Reads header blocks that use only the fixed table. It has no state.</summary>
public static class QpackDecoder
{
    /// <summary>Decodes a complete block. Returns false if it is not valid, and the connection must then end.</summary>
    public static bool TryDecode<TSink>(ReadOnlySpan<byte> block, ref TSink sink)
        where TSink : IHeaderSink, allows ref struct
    {
        // First come the number of table entries that the block needs, and a sign with a distance from
        // it. Without a table the first is zero, and then the distance cannot be negative.
        if (!TryReadInteger(ref block, 8, out int needed) || needed != 0
            || block.IsEmpty || block[0] >= 0x80 || !TryReadInteger(ref block, 7, out _))
        {
            return false;
        }

        // All strings of one line together cannot need more, because they come from the same block.
        byte[]? scratch = null;
        try
        {
            while (!block.IsEmpty)
            {
                byte first = block[0];
                if (first >= 0xC0)
                {
                    if (!TryReadInteger(ref block, 6, out int index) || index >= StaticTable.Count)
                    {
                        return false;
                    }

                    sink.OnHeader(StaticTable.Name(index), StaticTable.Value(index));
                    continue;
                }

                scratch ??= ArrayPool<byte>.Shared.Rent(Huffman.MaxDecoded(block.Length) + 1);
                Span<byte> free = scratch;
                ReadOnlySpan<byte> name;
                if (first is >= 0x50 and < 0x60 or >= 0x70 and < 0x80)
                {
                    if (!TryReadInteger(ref block, 4, out int index) || index >= StaticTable.Count)
                    {
                        return false;
                    }

                    name = StaticTable.Name(index);
                }
                else if (first is >= 0x20 and < 0x40)
                {
                    if (!TryReadString(ref block, 3, ref free, out name) || name.IsEmpty)
                    {
                        return false;
                    }
                }
                else
                {
                    // It refers to an entry of the table that does not exist.
                    return false;
                }

                if (!TryReadString(ref block, 7, ref free, out ReadOnlySpan<byte> value))
                {
                    return false;
                }

                sink.OnHeader(name, value);
            }

            return true;
        }
        finally
        {
            if (scratch is not null)
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }
        }
    }

    /// <summary>Reads a string whose length starts in the low bits of the first byte. The bit above them says if it is compressed.</summary>
    private static bool TryReadString(scoped ref ReadOnlySpan<byte> block, int prefixBits, scoped ref Span<byte> free, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (block.IsEmpty)
        {
            return false;
        }

        bool compressed = (block[0] >> prefixBits & 1) != 0;
        if (!TryReadInteger(ref block, prefixBits, out int length) || length > block.Length)
        {
            return false;
        }

        ReadOnlySpan<byte> raw = block[..length];
        block = block[length..];
        if (!compressed)
        {
            value = raw;
            return true;
        }

        if (!Huffman.TryDecode(raw, free, out int written))
        {
            return false;
        }

        value = free[..written];
        free = free[written..];
        return true;
    }

    /// <summary>Reads a number that starts in the low bits of the first byte.</summary>
    private static bool TryReadInteger(scoped ref ReadOnlySpan<byte> block, int prefixBits, out int value)
    {
        value = 0;
        if (block.IsEmpty)
        {
            return false;
        }

        int limit = (1 << prefixBits) - 1;
        value = block[0] & limit;
        block = block[1..];
        if (value < limit)
        {
            return true;
        }

        // Four more bytes reach 2^28, far above every limit. Longer forms only waste time.
        for (int shift = 0; shift < 28; shift += 7)
        {
            if (block.IsEmpty)
            {
                return false;
            }

            byte next = block[0];
            block = block[1..];
            value += (next & 0x7F) << shift;
            if (next < 0x80)
            {
                return true;
            }
        }

        return false;
    }
}
