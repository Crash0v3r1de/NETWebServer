using System.Buffers;
using System.Text;
using System.Text.RegularExpressions;

namespace NETWebServer.Http;

/// <summary>
/// A regular expression over bytes, as in nginx: each byte is one character. It runs in linear
/// time unless the pattern needs features that make this impossible.
/// </summary>
public sealed class ByteRegex
{
    /// <summary>How long a pattern that needs backtracking may take before the request is refused.</summary>
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    private const int StackChars = 512;

    private readonly Regex _regex;

    // PCRE numbers all groups from left to right. .NET numbers named groups after the others.
    private readonly int[] _numbered;
    private readonly (string Name, int Group)[] _named;

    private ByteRegex(string pattern, Regex regex, List<string?> groups)
    {
        Pattern = pattern;
        _regex = regex;
        int unnamed = 0;
        _numbered = [.. groups.Select(name => name is null ? ++unnamed : regex.GroupNumberFromName(name))];
        _named = [.. groups.Where(n => n is not null).Distinct().Select(n => (n!, regex.GroupNumberFromName(n!)))];
    }

    public string Pattern { get; }

    /// <summary>The names of the named groups.</summary>
    public IEnumerable<string> GroupNames => _named.Select(n => n.Name);

    public int GroupCount => _numbered.Length;

    /// <summary>Whether the pattern can take more than linear time and is stopped by a timeout instead.</summary>
    public bool Backtracks => !_regex.Options.HasFlag(RegexOptions.NonBacktracking);

    /// <summary>Returns null and an error message if the pattern is not valid.</summary>
    public static ByteRegex? Create(string pattern, bool ignoreCase, out string? error)
    {
        ArgumentNullException.ThrowIfNull(pattern);
        error = null;

        // The input is bytes, so letters outside ASCII must be bytes in the pattern too.
        string bytes = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(pattern)).Replace("(?P<", "(?<", StringComparison.Ordinal);
        RegexOptions options = RegexOptions.CultureInvariant | (ignoreCase ? RegexOptions.IgnoreCase : RegexOptions.None);
        try
        {
            Regex regex;
            try
            {
                regex = new Regex(bytes, options | RegexOptions.NonBacktracking);
            }
            catch (NotSupportedException)
            {
                regex = new Regex(bytes, options, MatchTimeout);
            }

            return new ByteRegex(pattern, regex, FindGroups(bytes));
        }
        catch (ArgumentException e)
        {
            error = $"invalid regular expression \"{pattern}\": {e.Message}";
            return null;
        }
    }

    /// <summary>Tests a value without storing groups.</summary>
    /// <exception cref="HttpFailure">The pattern took too long. The request must not go on as if it had not matched.</exception>
    public bool IsMatch(ReadOnlySpan<byte> value)
    {
        char[]? rented = value.Length > StackChars ? ArrayPool<char>.Shared.Rent(value.Length) : null;
        Span<char> text = rented ?? stackalloc char[StackChars];
        try
        {
            Encoding.Latin1.GetChars(value, text);
            return _regex.IsMatch(text[..value.Length]);
        }
        catch (RegexMatchTimeoutException)
        {
            throw TooSlow();
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    /// <summary>
    /// Tests a value. After a match, the groups are available as <c>$1</c> to <c>$9</c> and under
    /// the variables that <paramref name="slots"/> names.
    /// </summary>
    /// <param name="exchange">The request that keeps the groups.</param>
    /// <param name="value">The bytes to look at.</param>
    /// <param name="slots">Where each named group goes, in the order of <see cref="GroupNames"/>.</param>
    public bool Match(HttpExchange exchange, ReadOnlySpan<byte> value, ReadOnlySpan<int> slots)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        if (!IsMatch(value))
        {
            return false;
        }

        if (_numbered.Length == 0)
        {
            exchange.ClearCaptures();
            return true;
        }

        try
        {
            string text = Encoding.Latin1.GetString(value);
            Match match = _regex.Match(text);
            exchange.ClearCaptures();
            Span<byte> buffer = stackalloc byte[256];
            for (int i = 0; i < Math.Min(_numbered.Length, HttpExchange.MaxCaptures); i++)
            {
                exchange.SetCapture(i, ToBytes(match.Groups[_numbered[i]], buffer));
            }

            for (int i = 0; i < _named.Length; i++)
            {
                exchange.SetVariable(slots[i], ToBytes(match.Groups[_named[i].Group], buffer));
            }

            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            throw TooSlow();
        }
    }

    /// <summary>Tests a value and finds its first two groups, without storing anything.</summary>
    /// <exception cref="HttpFailure">The pattern took too long.</exception>
    public bool TrySplit(ReadOnlySpan<byte> value, out Range first, out Range second)
    {
        first = default;
        second = default;
        if (_numbered.Length < 2 || !IsMatch(value))
        {
            return false;
        }

        try
        {
            // One character is one byte, so the positions are the same.
            Match match = _regex.Match(Encoding.Latin1.GetString(value));
            Group one = match.Groups[_numbered[0]];
            Group two = match.Groups[_numbered[1]];
            first = one.Index..(one.Index + one.Length);
            second = two.Index..(two.Index + two.Length);
            return true;
        }
        catch (RegexMatchTimeoutException)
        {
            throw TooSlow();
        }
    }

    private static ReadOnlySpan<byte> ToBytes(Group group, Span<byte> buffer)
    {
        Span<byte> bytes = group.Length <= buffer.Length ? buffer[..group.Length] : new byte[group.Length];
        Encoding.Latin1.GetBytes(group.ValueSpan, bytes);
        return bytes;
    }

    private static HttpFailure TooSlow() => new(500, "a regular expression took too long");

    /// <summary>The capturing groups from left to right. Unnamed ones are null.</summary>
    private static List<string?> FindGroups(string pattern)
    {
        var groups = new List<string?>();
        bool inClass = false;
        for (int i = 0; i < pattern.Length; i++)
        {
            switch (pattern[i])
            {
                case '\\':
                    i++;
                    break;
                case '[' when !inClass:
                    inClass = true;

                    // A bracket directly after the opening is an ordinary character.
                    i += pattern.AsSpan(i + 1).StartsWith("^]") ? 2 : pattern.AsSpan(i + 1).StartsWith("]") ? 1 : 0;
                    break;
                case ']':
                    inClass = false;
                    break;
                case '(' when !inClass:
                    ReadOnlySpan<char> rest = pattern.AsSpan(i + 1);
                    if (!rest.StartsWith("?"))
                    {
                        groups.Add(null);
                    }
                    else if (rest.Length > 2 && ((rest[1] == '<' && rest[2] is not ('=' or '!')) || rest[1] == '\''))
                    {
                        int end = rest[2..].IndexOfAny('>', '\'');
                        groups.Add(rest.Slice(2, end).ToString());
                    }

                    break;
            }
        }

        return groups;
    }
}
