using System.Buffers;

namespace NETWebServer.Http;

/// <summary>
/// Turns the path of a request into the one form that everything else uses: decoded once, with
/// repeated slashes joined and dot segments resolved.
/// </summary>
public static class PathNormalizer
{
    private static readonly SearchValues<byte> Interesting = SearchValues.Create("%."u8);

    /// <summary>Whether the path is already in its final form, which saves copying it.</summary>
    public static bool IsNormal(ReadOnlySpan<byte> path)
    {
        if (path.IsEmpty || path[0] != '/' || path.IndexOf("//"u8) >= 0)
        {
            return false;
        }

        while (true)
        {
            int next = path.IndexOfAny(Interesting);
            if (next < 0)
            {
                return true;
            }

            // A dot matters only at the start of a segment. The path starts with a slash, so next > 0.
            if (path[next] == '%' || path[next - 1] == '/')
            {
                return false;
            }

            path = path[(next + 1)..];
            if (path.IsEmpty)
            {
                return true;
            }

            if (path[0] is (byte)'.' or (byte)'%')
            {
                // Keep the "previous byte" check valid for the shortened span.
                int skip = 0;
                while (skip < path.Length && path[skip] == '.')
                {
                    skip++;
                }

                if (skip < path.Length && path[skip] == '%')
                {
                    return false;
                }

                path = path[skip..];
            }
        }
    }

    /// <summary>
    /// Whether decoding is the only difference between a path as sent and its normal form. Dot
    /// segments and repeated slashes, encoded or not, are other differences.
    /// </summary>
    public static bool IsOnlyEncoded(ReadOnlySpan<byte> path, ReadOnlySpan<byte> normal)
    {
        int position = 0;
        for (int i = 0; i < path.Length; i++, position++)
        {
            byte b = path[i];
            if (b == '%')
            {
                if (i + 2 >= path.Length || !TryHex(path[i + 1], out int high) || !TryHex(path[i + 2], out int low))
                {
                    return false;
                }

                b = (byte)(high * 16 + low);
                i += 2;
            }

            if (position >= normal.Length || normal[position] != b)
            {
                return false;
            }
        }

        return position == normal.Length;
    }

    /// <summary>
    /// Writes the normal form. Returns false for a bad escape, NUL, a control character, or a path
    /// that climbs above the root.
    /// </summary>
    /// <param name="path">The raw path, starting with a slash and without the query.</param>
    /// <param name="destination">At least as long as the path.</param>
    /// <param name="length">The length of the result.</param>
    public static bool TryNormalize(ReadOnlySpan<byte> path, Span<byte> destination, out int length) =>
        TryNormalize(path, destination, decode: true, out length);

    /// <summary>The same for a path that the server built itself. It may contain anything a variable held, but no escapes.</summary>
    public static bool TryNormalizeDecoded(ReadOnlySpan<byte> path, Span<byte> destination, out int length) =>
        TryNormalize(path, destination, decode: false, out length);

    private static bool TryNormalize(ReadOnlySpan<byte> path, Span<byte> destination, bool decode, out int length)
    {
        length = 0;
        if (path.IsEmpty || path[0] != '/')
        {
            return false;
        }

        // First decode everything, then resolve segments. Doing both at once would treat an encoded
        // slash or dot differently from a plain one.
        int decoded = 0;
        for (int i = 0; i < path.Length; i++)
        {
            byte b = path[i];
            if (decode && b == '%')
            {
                if (i + 2 >= path.Length || !TryHex(path[i + 1], out int high) || !TryHex(path[i + 2], out int low))
                {
                    return false;
                }

                b = (byte)(high * 16 + low);
                i += 2;
            }

            if (b is < 0x20 or 0x7F)
            {
                return false;
            }

            destination[decoded++] = b;
        }

        ReadOnlySpan<byte> source = destination[..decoded];
        int position = 0;
        while (position < source.Length)
        {
            // source[position] is a slash here.
            int start = position + 1;
            int end = source[start..].IndexOf((byte)'/');
            end = end < 0 ? source.Length : start + end;
            ReadOnlySpan<byte> segment = source[start..end];
            bool last = end == source.Length;
            position = end;
            if (segment.IsEmpty || segment.SequenceEqual("."u8))
            {
                if (last)
                {
                    destination[length++] = (byte)'/';
                }
            }
            else if (segment.SequenceEqual(".."u8))
            {
                if (length == 0)
                {
                    return false;
                }

                length = destination[..length].LastIndexOf((byte)'/');
                if (last)
                {
                    destination[length++] = (byte)'/';
                }
            }
            else
            {
                // The result is never longer than what was read, so this only moves bytes left.
                destination[length++] = (byte)'/';
                segment.CopyTo(destination[length..]);
                length += segment.Length;
            }
        }

        return true;
    }

    private static bool TryHex(byte b, out int value)
    {
        value = b switch
        {
            >= (byte)'0' and <= (byte)'9' => b - '0',
            >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
            >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
            _ => -1,
        };
        return value >= 0;
    }
}
