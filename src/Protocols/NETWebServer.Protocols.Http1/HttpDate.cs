using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;

namespace NETWebServer.Protocols.Http1;

/// <summary>Dates in headers, following RFC 9110, section 5.6.7.</summary>
public static class HttpDate
{
    /// <summary>The number of characters that <see cref="Write"/> needs.</summary>
    public const int Length = 29;

    /// <param name="target">Room for <see cref="Length"/> characters.</param>
    /// <param name="seconds">Seconds since 1970.</param>
    public static void Write(Span<byte> target, long seconds) =>
        Utf8Formatter.TryFormat(DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime, target, out _, new StandardFormat('R'));

    /// <param name="value">The date as sent.</param>
    /// <param name="now">Seconds since 1970. One old form has only two digits for the year, whose century depends on it.</param>
    /// <param name="seconds">Seconds since 1970.</param>
    public static bool TryParse(ReadOnlySpan<byte> value, long now, out long seconds)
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

        // The name of the day says nothing new, and with two digits for the year it may not even fit.
        int comma = value.IndexOf(", "u8);
        bool isShort = comma > 0;
        if (!DateTimeOffset.TryParseExact(
            Encoding.ASCII.GetString(isShort ? value[(comma + 2)..] : value),
            isShort ? "dd-MMM-yy HH:mm:ss 'GMT'" : "ddd MMM d HH:mm:ss yyyy",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowInnerWhite,
            out date))
        {
            return false;
        }

        if (isShort)
        {
            // More than 50 years ahead means the last year with these digits.
            DateTimeOffset limit = DateTimeOffset.FromUnixTimeSeconds(now).AddYears(50);
            date = date > limit ? date.AddYears(-100) : date.AddYears(100) <= limit ? date.AddYears(100) : date;
        }

        seconds = date.ToUnixTimeSeconds();
        return true;
    }
}
