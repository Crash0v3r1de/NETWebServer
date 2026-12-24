using System.Globalization;
using System.Text;

namespace NETWebServer.Configuration;

/// <summary>Reads and writes the value types nginx uses.</summary>
public static class ConfigValue
{
    /// <summary>
    /// Writes a value so that it reads back exactly, whatever it contains. A caller can therefore
    /// never add a directive by accident or on purpose.
    /// </summary>
    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > 0 && value.All(IsPlain))
        {
            return value;
        }

        var quoted = new StringBuilder(value.Length + 8).Append('"');
        foreach (char c in value)
        {
            switch (c)
            {
                case '"' or '\\':
                    quoted.Append('\\').Append(c);
                    break;
                case '\t':
                    quoted.Append("\\t");
                    break;
                case '\r':
                    quoted.Append("\\r");
                    break;
                case '\n':
                    quoted.Append("\\n");
                    break;
                default:
                    if (char.IsControl(c))
                    {
                        throw new ArgumentException($"Control character 0x{(int)c:x2} cannot be stored in a configuration file.", nameof(value));
                    }

                    quoted.Append(c);
                    break;
            }
        }

        return quoted.Append('"').ToString();
    }

    /// <summary>Parses a size such as 512, 8k, 1m or 2g.</summary>
    public static bool TryParseSize(string text, out long bytes)
    {
        ArgumentNullException.ThrowIfNull(text);
        bytes = 0;
        if (text.Length == 0)
        {
            return false;
        }

        long unit = char.ToLowerInvariant(text[^1]) switch
        {
            'k' => 1L << 10,
            'm' => 1L << 20,
            'g' => 1L << 30,
            _ => 1,
        };
        ReadOnlySpan<char> digits = unit == 1 ? text : text.AsSpan(0, text.Length - 1);
        if (!TryParseDigits(digits, out long number) || number > long.MaxValue / unit)
        {
            return false;
        }

        bytes = number * unit;
        return true;
    }

    /// <summary>Parses a time such as 30, 30s, 500ms, 5m or 1h30m. A plain number is in seconds.</summary>
    public static bool TryParseTime(string text, out TimeSpan time)
    {
        ArgumentNullException.ThrowIfNull(text);
        time = default;
        long totalMs = 0;
        int position = 0;
        long previousUnit = long.MaxValue;
        while (position < text.Length)
        {
            int start = position;
            while (position < text.Length && char.IsAsciiDigit(text[position]))
            {
                position++;
            }

            if (!TryParseDigits(text.AsSpan(start, position - start), out long number))
            {
                return false;
            }

            int unitStart = position;
            while (position < text.Length && char.IsAsciiLetter(text[position]))
            {
                position++;
            }

            long unit = text.AsSpan(unitStart, position - unitStart) switch
            {
                "ms" => 1,
                "" or "s" => 1000,
                "m" => 60_000,
                "h" => 3_600_000,
                "d" => 86_400_000,
                "w" => 604_800_000,
                _ => 0,
            };

            // Units must get smaller, as nginx requires: 1h30m is valid, 30m1h is not.
            if (unit == 0 || unit >= previousUnit || number > (long.MaxValue / 20_000 - totalMs) / unit)
            {
                return false;
            }

            previousUnit = unit;
            totalMs += number * unit;
        }

        time = TimeSpan.FromMilliseconds(totalMs);
        return text.Length > 0;
    }

    public static bool TryParseDigits(ReadOnlySpan<char> text, out long value) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static bool IsPlain(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ':' or '=' or ',' or '+' or '%' or '@' or '*' or '~' or '^';
}
