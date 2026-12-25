using System.Buffers;

namespace NETWebServer.Protocols.Http2;

/// <summary>Takes the header lines of a block, one after another.</summary>
public interface IHeaderSink
{
    /// <summary>The bytes are valid only during the call, and nothing about them has been checked.</summary>
    void OnHeader(scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value);
}

/// <summary>
/// Reads the header blocks that one side of a connection sends. The table belongs to the
/// connection, so every block must be decoded, in order, even when nobody wants its content.
/// </summary>
public sealed class HpackDecoder
{
    private const int EntryOverhead = 32;

    private readonly int _allowedSize;
    private int _maxSize;

    // The dynamic table. Entries lie one after another in _bytes, the oldest first. The array has
    // twice the needed size, so that entries can stay in one piece and are moved only now and then.
    private byte[] _bytes = [];
    private Entry[] _entries = [];
    private int _oldest;
    private int _count;
    private int _size;
    private int _end;

    /// <param name="tableSize">The largest table the other side may use, as announced in the settings.</param>
    public HpackDecoder(int tableSize = Http2Defaults.HeaderTableSize)
    {
        _allowedSize = tableSize;
        _maxSize = tableSize;
    }

    /// <summary>Decodes a complete block. Returns false if it is not valid, and the connection must then end.</summary>
    public bool TryDecode<TSink>(ReadOnlySpan<byte> block, ref TSink sink)
        where TSink : IHeaderSink, allows ref struct
    {
        byte[]? scratch = null;
        try
        {
            bool mayResize = true;
            while (!block.IsEmpty)
            {
                byte first = block[0];
                if (first >= 0x80)
                {
                    if (!TryReadInteger(ref block, 7, out int index) || !TryGet(index, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value))
                    {
                        return false;
                    }

                    sink.OnHeader(name, value);
                }
                else if (first is >= 0x20 and < 0x40)
                {
                    // Only allowed before the first header of a block.
                    if (!mayResize || !TryReadInteger(ref block, 5, out int size) || size > _allowedSize)
                    {
                        return false;
                    }

                    _maxSize = size;
                    Evict(0);
                    continue;
                }
                else
                {
                    if (!TryReadLiteral(ref block, first >= 0x40, ref scratch, ref sink))
                    {
                        return false;
                    }
                }

                mayResize = false;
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

    private bool TryReadLiteral<TSink>(scoped ref ReadOnlySpan<byte> block, bool keep, ref byte[]? scratch, ref TSink sink)
        where TSink : IHeaderSink, allows ref struct
    {
        if (!TryReadInteger(ref block, keep ? 6 : 4, out int index))
        {
            return false;
        }

        // Both strings together cannot need more, because they come from the same block.
        int needed = Huffman.MaxDecoded(block.Length) + 1;
        if (scratch is null || scratch.Length < needed)
        {
            if (scratch is not null)
            {
                ArrayPool<byte>.Shared.Return(scratch);
            }

            scratch = ArrayPool<byte>.Shared.Rent(needed);
        }

        Span<byte> free = scratch;
        ReadOnlySpan<byte> name;
        if (index != 0)
        {
            if (!TryGet(index, out name, out _))
            {
                return false;
            }
        }
        else if (!TryReadString(ref block, ref free, out name) || name.IsEmpty)
        {
            return false;
        }

        if (!TryReadString(ref block, ref free, out ReadOnlySpan<byte> value))
        {
            return false;
        }

        // First use, then store: storing may drop or move the entry that the name comes from.
        sink.OnHeader(name, value);
        if (keep)
        {
            Add(name, value);
        }

        return true;
    }

    private static bool TryReadString(scoped ref ReadOnlySpan<byte> block, scoped ref Span<byte> free, out ReadOnlySpan<byte> value)
    {
        value = default;
        if (block.IsEmpty)
        {
            return false;
        }

        bool compressed = block[0] >= 0x80;
        if (!TryReadInteger(ref block, 7, out int length) || length > block.Length)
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

    // --- The dynamic table ---

    private bool TryGet(int index, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        name = default;
        value = default;
        if (index == 0)
        {
            return false;
        }

        if (index <= StaticTable.Count)
        {
            name = StaticTable.Name(index);
            value = StaticTable.Value(index);
            return true;
        }

        // The newest entry has the lowest number.
        int age = index - StaticTable.Count - 1;
        if (age >= _count)
        {
            return false;
        }

        Entry entry = _entries[(_oldest + _count - 1 - age) % _entries.Length];
        name = _bytes.AsSpan(entry.Start, entry.NameLength);
        value = _bytes.AsSpan(entry.Start + entry.NameLength, entry.ValueLength);
        return true;
    }

    private void Add(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value)
    {
        int length = name.Length + value.Length;
        if (length + EntryOverhead > _maxSize)
        {
            // Not an error: an entry that does not fit empties the table.
            Evict(_maxSize);
            return;
        }

        if (_entries.Length == 0)
        {
            // Many clients never store anything, so the memory is taken only now. The name may be
            // from the old arrays, which stay valid.
            _bytes = new byte[_allowedSize * 2];
            _entries = new Entry[_allowedSize / EntryOverhead];
        }

        // The name may come from an entry that is dropped or moved here, so it is copied first.
        // The free space behind the last entry is always enough for that, or the entries are moved.
        if (_end + length > _bytes.Length)
        {
            byte[] moved = new byte[_bytes.Length];
            int position = 0;
            for (int i = 0; i < _count; i++)
            {
                ref Entry entry = ref _entries[(_oldest + i) % _entries.Length];
                int size = entry.NameLength + entry.ValueLength;
                _bytes.AsSpan(entry.Start, size).CopyTo(moved.AsSpan(position));
                entry.Start = position;
                position += size;
            }

            name.CopyTo(moved.AsSpan(position));
            _bytes = moved;
            _end = position;
        }
        else
        {
            name.CopyTo(_bytes.AsSpan(_end));
        }

        value.CopyTo(_bytes.AsSpan(_end + name.Length));
        Evict(length + EntryOverhead);
        _entries[(_oldest + _count) % _entries.Length] = new Entry { Start = _end, NameLength = name.Length, ValueLength = value.Length };
        _count++;
        _end += length;
        _size += length + EntryOverhead;
    }

    /// <summary>Drops the oldest entries until so many bytes are free.</summary>
    private void Evict(int needed)
    {
        while (_count > 0 && _size + needed > _maxSize)
        {
            Entry entry = _entries[_oldest];
            _size -= entry.NameLength + entry.ValueLength + EntryOverhead;
            _oldest = (_oldest + 1) % _entries.Length;
            _count--;
        }
    }

    private struct Entry
    {
        public int Start;
        public int NameLength;
        public int ValueLength;
    }
}
