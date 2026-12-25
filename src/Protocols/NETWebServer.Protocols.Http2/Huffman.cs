namespace NETWebServer.Protocols.Http2;

/// <summary>The fixed Huffman code of RFC 7541, appendix B.</summary>
/// <remarks>
/// The code is canonical: codes of one length follow each other in the order of their symbols, and
/// longer codes continue after shorter ones. The lengths therefore describe all of it.
/// </remarks>
internal static class Huffman
{
    private const int MinBits = 5;
    private const int MaxBits = 30;

    /// <summary>Codes up to this length are found with one look into a table. All common characters are.</summary>
    private const int FastBits = 9;

    private static readonly byte[] Lengths =
    [
        13, 23, 28, 28, 28, 28, 28, 28, 28, 24, 30, 28, 28, 30, 28, 28, 28, 28, 28, 28, 28, 28, 30, 28, 28, 28, 28, 28, 28, 28, 28, 28,
        6, 10, 10, 12, 13, 6, 8, 11, 10, 10, 8, 11, 8, 6, 6, 6, 5, 5, 5, 6, 6, 6, 6, 6, 6, 6, 7, 8, 15, 6, 12, 10,
        13, 6, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 8, 7, 8, 13, 19, 13, 14, 6,
        15, 5, 6, 5, 6, 5, 6, 6, 6, 5, 7, 7, 6, 6, 6, 5, 6, 7, 6, 5, 5, 6, 7, 7, 7, 7, 7, 15, 11, 14, 13, 28,
        20, 22, 20, 20, 22, 22, 22, 23, 22, 23, 23, 23, 23, 23, 24, 23, 24, 24, 22, 23, 24, 23, 23, 23, 23, 21, 22, 23, 22, 23, 23, 24,
        22, 21, 20, 22, 22, 23, 23, 21, 23, 22, 22, 24, 21, 22, 23, 23, 21, 21, 22, 21, 23, 22, 23, 23, 20, 22, 22, 22, 23, 22, 22, 23,
        26, 26, 20, 19, 22, 23, 22, 25, 26, 26, 26, 27, 27, 26, 24, 25, 19, 21, 26, 27, 27, 26, 27, 24, 21, 21, 26, 26, 28, 27, 27, 27,
        20, 24, 20, 21, 22, 21, 21, 23, 22, 22, 25, 25, 24, 24, 26, 23, 26, 27, 26, 26, 27, 27, 27, 27, 27, 28, 27, 27, 27, 27, 27, 26,
    ];

    private static readonly Tables Code = new();

    /// <summary>Decodes a complete string. Returns false if it is not valid.</summary>
    /// <param name="source">The encoded string.</param>
    /// <param name="destination">At least <see cref="MaxDecoded"/> bytes.</param>
    /// <param name="written">The length of the result.</param>
    public static bool TryDecode(ReadOnlySpan<byte> source, Span<byte> destination, out int written)
    {
        Tables code = Code;
        ulong bits = 0;
        int count = 0;
        int position = 0;
        written = 0;
        while (true)
        {
            while (count <= 56 && position < source.Length)
            {
                bits |= (ulong)source[position++] << (56 - count);
                count += 8;
            }

            if (count < MinBits)
            {
                break;
            }

            ushort fast = code.Fast[(int)(bits >> (64 - FastBits))];
            int length = fast >> 8;
            byte symbol = (byte)fast;
            if (length == 0)
            {
                uint start = (uint)(bits >> (64 - MaxBits));
                length = FastBits + 1;
                while (length <= MaxBits && start >= code.End[length])
                {
                    length++;
                }

                // Only the end marker, which must not appear, lies behind the last code.
                if (length > MaxBits)
                {
                    return count < 8 && IsPadding(bits, count);
                }

                symbol = code.Symbols[code.FirstSymbol[length] + (int)((start - code.Start[length]) >> (MaxBits - length))];
            }

            if (length > count)
            {
                break;
            }

            destination[written++] = symbol;
            bits <<= length;
            count -= length;
        }

        // The rest must be shorter than a byte and only ones, which are the start of the end marker.
        return count < 8 && IsPadding(bits, count);
    }

    /// <summary>The most bytes that so many encoded bytes can stand for.</summary>
    public static int MaxDecoded(int encoded) => (int)((long)encoded * 8 / MinBits);

    public static int EncodedLength(ReadOnlySpan<byte> source)
    {
        long bits = 0;
        foreach (byte symbol in source)
        {
            bits += Lengths[symbol];
        }

        return (int)((bits + 7) / 8);
    }

    /// <summary>Encodes into exactly <see cref="EncodedLength"/> bytes.</summary>
    public static void Encode(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        uint[] codes = Code.Codes;
        ulong bits = 0;
        int count = 0;
        int position = 0;
        foreach (byte symbol in source)
        {
            int length = Lengths[symbol];
            bits = bits << length | codes[symbol];
            count += length;
            while (count >= 8)
            {
                count -= 8;
                destination[position++] = (byte)(bits >> count);
            }
        }

        if (count > 0)
        {
            destination[position] = (byte)(bits << (8 - count) | (0xFFu >> count));
        }
    }

    private static bool IsPadding(ulong bits, int count) => count == 0 || bits >> (64 - count) == (1UL << count) - 1;

    /// <summary>Everything that follows from the lengths. It never changes after it is made.</summary>
    private sealed class Tables
    {
        /// <summary>The code of each symbol.</summary>
        public readonly uint[] Codes = new uint[256];

        /// <summary>For the next nine bits: the length of the code times 256, and its symbol. Zero for longer codes.</summary>
        public readonly ushort[] Fast = new ushort[1 << FastBits];

        /// <summary>The symbols in the order of their codes.</summary>
        public readonly byte[] Symbols = new byte[256];

        // For each length: the first code and the one after the last, both as if they had 30 bits,
        // and where its symbols start.
        public readonly uint[] Start = new uint[MaxBits + 1];
        public readonly uint[] End = new uint[MaxBits + 1];
        public readonly int[] FirstSymbol = new int[MaxBits + 1];

        public Tables()
        {
            uint code = 0;
            int index = 0;
            for (int length = MinBits; length <= MaxBits; length++)
            {
                code <<= 1;
                FirstSymbol[length] = index;
                Start[length] = code << (MaxBits - length);
                for (int symbol = 0; symbol < 256; symbol++)
                {
                    if (Lengths[symbol] != length)
                    {
                        continue;
                    }

                    if (length <= FastBits)
                    {
                        Fast.AsSpan((int)(code << (FastBits - length)), 1 << (FastBits - length)).Fill((ushort)(length << 8 | symbol));
                    }

                    Symbols[index++] = (byte)symbol;
                    Codes[symbol] = code++;
                }

                End[length] = code << (MaxBits - length);
            }
        }
    }
}
