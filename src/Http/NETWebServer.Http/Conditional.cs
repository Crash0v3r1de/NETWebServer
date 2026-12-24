using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;
using NETWebServer.Core;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http;

/// <summary>Conditional requests and ranges, following RFC 9110 sections 13 and 14.</summary>
internal static class Conditional
{
    /// <summary>Turns a complete answer into 304, 412, 206 or 416 where the request asks for it.</summary>
    public static void Apply(HttpExchange exchange)
    {
        if (exchange.LastModified is null && exchange.ETag.IsEmpty && !exchange.AcceptsRanges)
        {
            return;
        }

        if (exchange.Status != 200)
        {
            // For example a file that is used as an error page.
            return;
        }

        bool read = exchange.Method is Protocols.Http1.HttpMethod.Get or Protocols.Http1.HttpMethod.Head;
        if (!Precondition(exchange))
        {
            ErrorPages.Set(exchange, 412);
            return;
        }

        AddValidators(exchange);
        if (read && IsUnchanged(exchange))
        {
            exchange.Status = 304;
            exchange.ContentType = default;
            exchange.ContentLength = null;
            exchange.AcceptsRanges = false;
            return;
        }

        if (exchange.AcceptsRanges && exchange.ContentLength is { } length)
        {
            ApplyRange(exchange, length);
        }
    }

    private static void AddValidators(HttpExchange exchange)
    {
        if (exchange.LastModified is { } seconds)
        {
            Span<byte> date = stackalloc byte[29];
            if (Utf8Formatter.TryFormat(DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime, date, out int length, new StandardFormat('R')))
            {
                exchange.AddHeader("Last-Modified"u8, date[..length]);
            }
        }

        if (!exchange.ETag.IsEmpty)
        {
            exchange.AddHeader("ETag"u8, exchange.ETag.Span);
        }
    }

    private static bool Precondition(HttpExchange exchange)
    {
        if (exchange.TryGetHeader(KnownHeader.IfMatch, out ReadOnlySpan<byte> tags))
        {
            return Matches(tags, exchange.ETag.Span, weak: false);
        }

        return !exchange.TryGetHeader(KnownHeader.IfUnmodifiedSince, out ReadOnlySpan<byte> date)
            || !TryParseDate(date, out long since)
            || (exchange.LastModified is { } modified && modified <= since);
    }

    private static bool IsUnchanged(HttpExchange exchange)
    {
        if (exchange.TryGetHeader(KnownHeader.IfNoneMatch, out ReadOnlySpan<byte> tags))
        {
            // A tag decides alone; the date is less exact.
            return Matches(tags, exchange.ETag.Span, weak: true);
        }

        return exchange.LastModified is { } modified
            && exchange.TryGetHeader(KnownHeader.IfModifiedSince, out ReadOnlySpan<byte> date)
            && TryParseDate(date, out long since)
            && modified <= since;
    }

    private static void ApplyRange(HttpExchange exchange, long length)
    {
        if (exchange.Method != Protocols.Http1.HttpMethod.Get
            || !exchange.TryGetHeader(KnownHeader.Range, out ReadOnlySpan<byte> range)
            || !IfRange(exchange))
        {
            exchange.AddHeader("Accept-Ranges"u8, "bytes"u8);
            return;
        }

        Span<byte> text = stackalloc byte[80];
        var writer = new ByteWriter(text);
        writer.Append("bytes "u8);
        switch (ParseRange(range, length, out long start, out long count))
        {
            case RangeResult.Valid:
                writer.Append(start);
                writer.Append((byte)'-');
                writer.Append(start + count - 1);
                writer.Append((byte)'/');
                writer.Append(length);
                exchange.Status = 206;
                exchange.RangeStart = start;
                exchange.ContentLength = count;
                exchange.AddHeader("Content-Range"u8, writer.Written);
                break;

            case RangeResult.OutOfReach:
                writer.Append("*/"u8);
                writer.Append(length);
                ErrorPages.Set(exchange, 416);
                exchange.AddHeader("Content-Range"u8, writer.Written);
                break;

            default:
                exchange.AddHeader("Accept-Ranges"u8, "bytes"u8);
                break;
        }
    }

    private static bool IfRange(HttpExchange exchange)
    {
        if (!exchange.TryGetHeader(KnownHeader.IfRange, out ReadOnlySpan<byte> value))
        {
            return true;
        }

        return value.EndsWith("\""u8)
            ? !value.StartsWith("W/"u8) && value.SequenceEqual(exchange.ETag.Span)
            : TryParseDate(value, out long date) && exchange.LastModified == date;
    }

    internal enum RangeResult
    {
        /// <summary>Not understood, or several ranges. The complete content is a correct answer to both.</summary>
        Ignore,
        Valid,
        OutOfReach,
    }

    internal static RangeResult ParseRange(ReadOnlySpan<byte> value, long length, out long start, out long count)
    {
        start = 0;
        count = 0;
        if (value.Length < 7 || !Ascii.EqualsIgnoreCase(value[..6], "bytes="u8))
        {
            return RangeResult.Ignore;
        }

        ReadOnlySpan<byte> range = HttpSyntax.TrimWhitespace(value[6..]);
        int dash = range.IndexOf((byte)'-');
        if (dash < 0 || range.Contains((byte)','))
        {
            return RangeResult.Ignore;
        }

        ReadOnlySpan<byte> first = range[..dash];
        ReadOnlySpan<byte> last = range[(dash + 1)..];
        if (first.IsEmpty)
        {
            // The last bytes of the content.
            if (!HttpSyntax.TryParseLength(last, out long suffix))
            {
                return RangeResult.Ignore;
            }

            count = Math.Min(suffix, length);
            start = length - count;
            return count == 0 ? RangeResult.OutOfReach : RangeResult.Valid;
        }

        long end = long.MaxValue - 1;
        if (!HttpSyntax.TryParseLength(first, out start) || (!last.IsEmpty && (!HttpSyntax.TryParseLength(last, out end) || end < start)))
        {
            return RangeResult.Ignore;
        }

        if (start >= length)
        {
            return RangeResult.OutOfReach;
        }

        count = Math.Min(end, length - 1) - start + 1;
        return RangeResult.Valid;
    }

    /// <summary>Whether a list of entity tags contains this one.</summary>
    internal static bool Matches(ReadOnlySpan<byte> list, ReadOnlySpan<byte> tag, bool weak)
    {
        if (HttpSyntax.TrimWhitespace(list).SequenceEqual("*"u8))
        {
            return true;
        }

        if (tag.IsEmpty || (!weak && tag.StartsWith("W/"u8)))
        {
            return false;
        }

        ReadOnlySpan<byte> wanted = tag.StartsWith("W/"u8) ? tag[2..] : tag;
        while (true)
        {
            // A comma may be part of a tag, so tags are read by their quotes.
            int open = list.IndexOf((byte)'"');
            if (open < 0)
            {
                return false;
            }

            int close = list[(open + 1)..].IndexOf((byte)'"');
            if (close < 0)
            {
                return false;
            }

            bool isWeak = open >= 2 && list[(open - 2)..open].SequenceEqual("W/"u8);
            if ((weak || !isWeak) && list.Slice(open, close + 2).SequenceEqual(wanted))
            {
                return true;
            }

            list = list[(open + close + 2)..];
        }
    }

    internal static bool TryParseDate(ReadOnlySpan<byte> value, out long seconds)
    {
        seconds = 0;
        if (value.Length == 29 && Utf8Parser.TryParse(value, out DateTimeOffset date, out int used, 'R') && used == 29)
        {
            seconds = date.ToUnixTimeSeconds();
            return true;
        }

        // Two older forms that RFC 9110 still requires. They are rare, so a string does no harm.
        if (value.Length is < 24 or > 40)
        {
            return false;
        }

        string[] formats = ["dddd, dd-MMM-yy HH:mm:ss 'GMT'", "ddd MMM d HH:mm:ss yyyy"];
        bool ok = DateTimeOffset.TryParseExact(
            Encoding.ASCII.GetString(value),
            formats,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowInnerWhite,
            out date);
        seconds = ok ? date.ToUnixTimeSeconds() : 0;
        return ok;
    }
}
