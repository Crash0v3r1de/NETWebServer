using System.Text;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http;

public enum HostNameKind
{
    Exact,

    /// <summary><c>*.example.com</c></summary>
    AnyStart,

    /// <summary><c>.example.com</c>, which is the name itself and everything below it.</summary>
    NameAndBelow,

    /// <summary><c>www.example.*</c></summary>
    AnyEnd,

    Regex,
}

/// <summary>One name or pattern, as in <c>server_name</c>.</summary>
public sealed class HostName
{
    private HostName(string text, HostNameKind kind, string key, ByteRegex? regex = null)
    {
        Text = text;
        Kind = kind;
        Key = key;
        Regex = regex;
    }

    /// <summary>The name as it was written, in lower case.</summary>
    public string Text { get; }

    public HostNameKind Kind { get; }

    /// <summary>The fixed part, with a dot at the side of the wildcard.</summary>
    internal string Key { get; }

    public ByteRegex? Regex { get; }

    /// <summary>The variables that receive the named groups of <see cref="Regex"/>.</summary>
    public int[] Slots { get; set; } = [];

    public static HostName? Parse(string text, out string? error)
    {
        ArgumentNullException.ThrowIfNull(text);
        error = null;
        if (text.StartsWith('~'))
        {
            ByteRegex? regex = ByteRegex.Create(text[1..], ignoreCase: true, out error);
            return regex is null ? null : new HostName(text, HostNameKind.Regex, "", regex);
        }

        string name = text.ToLowerInvariant();
        if (name is "" or "_")
        {
            return new HostName(name, HostNameKind.Exact, name);
        }

        (HostNameKind kind, string key, string fixedPart) = name switch
        {
            ['*', '.', ..] => (HostNameKind.AnyStart, name[1..], name[2..]),
            ['.', ..] => (HostNameKind.NameAndBelow, name, name[1..]),
            [.., '.', '*'] => (HostNameKind.AnyEnd, name[..^1], name[..^2]),
            _ => (HostNameKind.Exact, name.TrimEnd('.'), name),
        };
        if (!HttpSyntax.IsHost(Encoding.UTF8.GetBytes(fixedPart)) || (fixedPart.Contains(':', StringComparison.Ordinal) && !fixedPart.StartsWith('[')))
        {
            error = $"invalid server name \"{text}\"; a \"*\" is allowed only as the whole first or last part";
            return null;
        }

        return new HostName(name, kind, key);
    }
}

/// <summary>
/// Finds a value by host name in nginx's order: exact names, the longest wildcard at the start, the
/// longest wildcard at the end, then regular expressions as written.
/// </summary>
public sealed class HostNames<T>
    where T : class
{
    private readonly Dictionary<string, T> _exact = [];
    private readonly Dictionary<string, T> _endings = [];
    private readonly Dictionary<string, T> _starts = [];
    private readonly List<(HostName Name, T Value)> _regexes = [];

    public int Count { get; private set; }

    /// <summary>Returns false if the name is already there with another value.</summary>
    public bool Add(HostName name, T value)
    {
        ArgumentNullException.ThrowIfNull(name);
        Count++;
        switch (name.Kind)
        {
            case HostNameKind.Regex:
                _regexes.Add((name, value));
                return true;
            case HostNameKind.AnyStart:
                return Add(_endings, name.Key, value);
            case HostNameKind.NameAndBelow:
                return Add(_exact, name.Key[1..], value) & Add(_endings, name.Key, value);
            case HostNameKind.AnyEnd:
                return Add(_starts, name.Key, value);
            default:
                return Add(_exact, name.Key, value);
        }
    }

    /// <param name="host">A host without its port, in any case.</param>
    /// <param name="exchange">Receives the groups of a regular expression.</param>
    public T? Find(ReadOnlySpan<byte> host, HttpExchange? exchange)
    {
        if (Count == 0 || host.IsEmpty || host.Length > 255)
        {
            return null;
        }

        // "example.com." is the same name as "example.com".
        host = host[^1] == '.' ? host[..^1] : host;
        Span<char> name = stackalloc char[host.Length];
        for (int i = 0; i < host.Length; i++)
        {
            name[i] = (char)(host[i] is >= (byte)'A' and <= (byte)'Z' ? host[i] | 0x20 : host[i]);
        }

        if (_exact.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name, out T? value))
        {
            return value;
        }

        if (_endings.Count > 0)
        {
            // From the left, so the longest ending is found first.
            var endings = _endings.GetAlternateLookup<ReadOnlySpan<char>>();
            for (int i = 1; i < name.Length; i++)
            {
                if (name[i] == '.' && endings.TryGetValue(name[i..], out value))
                {
                    return value;
                }
            }
        }

        if (_starts.Count > 0)
        {
            var starts = _starts.GetAlternateLookup<ReadOnlySpan<char>>();
            for (int i = name.Length - 2; i > 0; i--)
            {
                if (name[i] == '.' && starts.TryGetValue(name[..(i + 1)], out value))
                {
                    return value;
                }
            }
        }

        foreach ((HostName pattern, T found) in _regexes)
        {
            if (exchange is null ? pattern.Regex!.IsMatch(host) : pattern.Regex!.Match(exchange, host, pattern.Slots))
            {
                return found;
            }
        }

        return null;
    }

    private static bool Add(Dictionary<string, T> names, string key, T value) =>
        names.TryAdd(key, value) || ReferenceEquals(names[key], value);
}
