using System.Buffers;
using NETWebServer.Core;

namespace NETWebServer.Logging;

/// <summary>Escapes untrusted text, so that no client can forge or break a log entry.</summary>
public static class LogEscape
{
    private static readonly SearchValues<byte> Unsafe = SearchValues.Create(
        [.. Enumerable.Range(0, 32).Select(b => (byte)b), (byte)'"', (byte)'\\', .. Enumerable.Range(127, 129).Select(b => (byte)b)]);

    private const int LongestEscape = 6;

    /// <summary>Ends a value that was longer than its limit.</summary>
    private static ReadOnlySpan<byte> Cut => "..."u8;

    /// <summary>nginx's default escaping: control, quote, backslash and non-ASCII bytes become <c>\xHH</c>.</summary>
    public static void Text(ref ByteWriter writer, scoped ReadOnlySpan<byte> value, int maxBytes = int.MaxValue)
    {
        long end = Math.Max(writer.Length + (long)maxBytes - Cut.Length, writer.Length);
        while (true)
        {
            int next = value.IndexOfAny(Unsafe);
            ReadOnlySpan<byte> safe = next < 0 ? value : value[..next];
            long free = end - writer.Length;
            if (safe.Length > free || (next >= 0 && free - safe.Length < LongestEscape))
            {
                // Between two characters, so the entry stays valid.
                writer.Append(safe[..(int)Math.Min(safe.Length, free)]);
                writer.Append(Cut);
                return;
            }

            writer.Append(safe);
            if (next < 0)
            {
                return;
            }

            Hex(ref writer, "\\x"u8, value[next]);
            value = value[(next + 1)..];
        }
    }

    /// <summary>The inside of a JSON string. Invalid UTF-8 becomes U+FFFD, so the output is always valid.</summary>
    public static void Json(ref ByteWriter writer, scoped ReadOnlySpan<byte> value, int maxBytes = int.MaxValue)
    {
        long end = Math.Max(writer.Length + (long)maxBytes - Cut.Length, writer.Length);
        while (true)
        {
            int next = value.IndexOfAny(Unsafe);
            ReadOnlySpan<byte> safe = next < 0 ? value : value[..next];
            long free = end - writer.Length;
            if (safe.Length > free || (next >= 0 && free - safe.Length < LongestEscape))
            {
                // Between two characters, so the entry stays valid.
                writer.Append(safe[..(int)Math.Min(safe.Length, free)]);
                writer.Append(Cut);
                return;
            }

            writer.Append(safe);
            if (next < 0)
            {
                return;
            }

            value = value[next..];
            byte b = value[0];
            switch (b)
            {
                case (byte)'"' or (byte)'\\':
                    writer.Append((byte)'\\');
                    writer.Append(b);
                    value = value[1..];
                    break;
                case (byte)'\n':
                    writer.Append("\\n"u8);
                    value = value[1..];
                    break;
                case (byte)'\r':
                    writer.Append("\\r"u8);
                    value = value[1..];
                    break;
                case (byte)'\t':
                    writer.Append("\\t"u8);
                    value = value[1..];
                    break;
                case < 32 or 127:
                    Hex(ref writer, "\\u00"u8, b);
                    value = value[1..];
                    break;
                default:
                    OperationStatus status = System.Text.Rune.DecodeFromUtf8(value, out System.Text.Rune rune, out int length);
                    if (status == OperationStatus.Done && IsMisleading(rune.Value))
                    {
                        writer.Append("\\u"u8);
                        writer.AppendFormatted(rune.Value, "X4");
                    }
                    else
                    {
                        writer.Append(status == OperationStatus.Done ? value[..length] : "\uFFFD"u8);
                    }

                    value = value[Math.Max(length, 1)..];
                    break;
            }
        }
    }

    /// <summary>
    /// Terminal control characters, line breaks other than CR and LF, and characters that reverse the
    /// reading direction. They can make an entry look different from what it says.
    /// </summary>
    private static bool IsMisleading(int rune) =>
        rune is (>= 0x80 and <= 0x9F) or 0x061C or 0x200E or 0x200F or (>= 0x2028 and <= 0x202E) or (>= 0x2066 and <= 0x2069);

    private static void Hex(ref ByteWriter writer, scoped ReadOnlySpan<byte> prefix, byte value)
    {
        writer.Append(prefix);
        writer.Append("0123456789ABCDEF"u8[value >> 4]);
        writer.Append("0123456789ABCDEF"u8[value & 15]);
    }
}
