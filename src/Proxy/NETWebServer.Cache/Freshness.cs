using System.Buffers.Text;
using System.Text;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Cache;

/// <summary>Response headers that the configuration tells the cache not to follow.</summary>
[Flags]
public enum IgnoredHeaders
{
    None = 0,
    AccelExpires = 1,
    Expires = 2,
    CacheControl = 4,
    SetCookie = 8,
    Vary = 16,
}

/// <summary>How long a stored response may be used. Times are seconds since 1970.</summary>
/// <param name="Since">When the response was made by its server, or found to be still valid.</param>
/// <param name="Until">From then on the server must be asked.</param>
/// <param name="WhileRevalidating">Seconds after <paramref name="Until"/> in which the old response may be used while a new one is fetched.</param>
/// <param name="IfError">Seconds after <paramref name="Until"/> in which it may be used if the server fails.</param>
/// <param name="MustRevalidate">Whether the server forbids every use after <paramref name="Until"/>.</param>
/// <param name="IsPublic">Whether it may also be given to requests with an Authorization header.</param>
public sealed record Freshness(long Since, long Until, int WhileRevalidating, int IfError, bool MustRevalidate, bool IsPublic)
{
    /// <summary>What the Date header says. It must not change while the response is stored (RFC 9110, 6.6.1).</summary>
    public long Date { get; init; }

    public bool IsFresh(long now) => now < Until;

    public bool MayUseWhileRevalidating(long now) => !MustRevalidate && now < Until + WhileRevalidating;

    public bool MayUseIfError(long now) => !MustRevalidate && now < Until + IfError;
}

/// <summary>Reads what a response says about caching, following RFC 9111 and nginx's own headers.</summary>
/// <param name="now">Seconds since 1970.</param>
public struct CacheRules(long now)
{
    /// <summary>More names in a Vary header than this are not worth storing.</summary>
    private const int MaxVaryBytes = 1024;

    private bool _forbids;
    private bool _hasSetCookie;
    private bool _isPublic;
    private bool _mustRevalidate;
    private long? _maxAge;
    private long? _sharedAge;
    private long? _expires;
    private bool _hasExpires;
    private long? _accelExpires;
    private bool _accelIsTime;
    private long _date;
    private long? _age;
    private int _whileRevalidating;
    private int _ifError;

    /// <summary>The names of request headers that the response depends on, in lower case and sorted, or null.</summary>
    public string? Vary { get; private set; }

    /// <summary>Looks at one header of the response.</summary>
    public void Read(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value, IgnoredHeaders ignored)
    {
        switch (name.Length)
        {
            case 3 when Is(name, "age"u8):
                // RFC 9111, 5.1: only the first value counts, also if several lines have one.
                int comma = value.IndexOf((byte)',');
                _age ??= TryParseSeconds(comma < 0 ? value : value[..comma], out long age) ? age : 0;
                break;
            case 4 when Is(name, "date"u8):
                _date = HttpDate.TryParse(value, now, out long date) ? date : 0;
                break;
            case 4 when Is(name, "vary"u8) && !ignored.HasFlag(IgnoredHeaders.Vary):
                ReadVary(value);
                break;
            case 7 when Is(name, "expires"u8) && !ignored.HasFlag(IgnoredHeaders.Expires):
                _hasExpires = true;

                // Two of them, or one that is no date, mean that it is already too old.
                _expires = _expires is null && HttpDate.TryParse(value, now, out long expires) ? expires : 0;
                break;
            case 10 when Is(name, "set-cookie"u8) && !ignored.HasFlag(IgnoredHeaders.SetCookie):
                _hasSetCookie = true;
                break;
            case 13 when Is(name, "cache-control"u8) && !ignored.HasFlag(IgnoredHeaders.CacheControl):
                ReadControl(value);
                break;
            case 15 when Is(name, "x-accel-expires"u8) && !ignored.HasFlag(IgnoredHeaders.AccelExpires):
                _accelIsTime = value.StartsWith("@"u8);
                _accelExpires = TryParseSeconds(_accelIsTime ? value[1..] : value, out long accel) ? accel : 0;
                break;
        }
    }

    /// <summary>Decides whether the response may be stored. Returns null if not.</summary>
    /// <param name="status">Its status.</param>
    /// <param name="configured">Seconds from the configuration for this status, if the response says nothing itself.</param>
    /// <param name="hadAuthorization">Whether the request had an Authorization header.</param>
    public readonly Freshness? Decide(int status, long? configured, bool hadAuthorization)
    {
        // A partial answer or "not modified" is no complete response.
        if (status is < 200 or 206 or 304 || _hasSetCookie || Vary == "*")
        {
            return null;
        }

        long age = _age ?? 0;
        long seconds;
        if (_accelExpires is { } accel)
        {
            // Made for the proxy, so it goes before what is meant for everybody.
            seconds = _accelIsTime ? accel - now : accel;
        }
        else if (_forbids)
        {
            return null;
        }
        else if ((_sharedAge ?? _maxAge) is { } limit)
        {
            seconds = limit - age;
        }
        else if (_hasExpires)
        {
            seconds = _expires!.Value - (_date > 0 ? _date : now) - age;
        }
        else if (configured is { } value)
        {
            return value <= 0 || (hadAuthorization && !_isPublic) ? null : Make(now, value);
        }
        else
        {
            return null;
        }

        bool isShared = _isPublic || _sharedAge is not null;
        if (seconds <= 0 || (hadAuthorization && !isShared) || (configured is null && !IsUsual(status)))
        {
            return null;
        }

        return Make(now - age, seconds) with { IsPublic = isShared };
    }

    private readonly Freshness Make(long since, long seconds) =>
        new(since, now + Math.Min(seconds, int.MaxValue), _whileRevalidating, _ifError, _mustRevalidate, _isPublic) { Date = _date > 0 ? _date : now };

    /// <summary>Statuses whose meaning allows caching without more being said in the configuration.</summary>
    private static bool IsUsual(int status) => status is 200 or 203 or 204 or 300 or 301 or 302 or 307 or 308 or 404 or 405 or 410 or 414 or 501;

    private void ReadControl(ReadOnlySpan<byte> value)
    {
        while (NextItem(ref value, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> argument))
        {
            // With a list of fields these two forbid less. Like nginx we take the careful reading.
            if (Is(name, "no-store"u8) || Is(name, "private"u8) || Is(name, "no-cache"u8))
            {
                _forbids = true;
            }
            else if (Is(name, "public"u8))
            {
                _isPublic = true;
            }
            else if (Is(name, "must-revalidate"u8) || Is(name, "proxy-revalidate"u8))
            {
                _mustRevalidate = true;
            }
            else if (Is(name, "max-age"u8))
            {
                _maxAge = Shorter(_maxAge, argument);
            }
            else if (Is(name, "s-maxage"u8))
            {
                _sharedAge = Shorter(_sharedAge, argument);
            }
            else if (Is(name, "stale-while-revalidate"u8))
            {
                _whileRevalidating = TryParseSeconds(argument, out long seconds) ? (int)seconds : 0;
            }
            else if (Is(name, "stale-if-error"u8))
            {
                _ifError = TryParseSeconds(argument, out long seconds) ? (int)seconds : 0;
            }
        }
    }

    /// <summary>A value that is given twice or is no number counts as the shorter time.</summary>
    private static long Shorter(long? before, ReadOnlySpan<byte> value) =>
        Math.Min(before ?? long.MaxValue, TryParseSeconds(value, out long seconds) ? seconds : 0);

    private void ReadVary(ReadOnlySpan<byte> value)
    {
        var names = new SortedSet<string>((Vary ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        foreach (Range range in value.Split((byte)','))
        {
            ReadOnlySpan<byte> name = HttpSyntax.TrimWhitespace(value[range]);
            if (name.IsEmpty)
            {
                continue;
            }

            if (!HttpSyntax.IsToken(name) || name.SequenceEqual("*"u8))
            {
                Vary = "*";
                return;
            }

            names.Add(Encoding.ASCII.GetString(name).ToLowerInvariant());
        }

        if (Vary == "*")
        {
            return;
        }

        string all = string.Join(',', names);
        Vary = all.Length == 0 ? null : all.Length > MaxVaryBytes ? "*" : all;
    }

    /// <summary>Takes the next <c>name=value</c> from a list. A value may have quotes, and commas inside them.</summary>
    private static bool NextItem(ref ReadOnlySpan<byte> list, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        list = list.TrimStart(" \t,"u8);
        name = value = default;
        if (list.IsEmpty)
        {
            return false;
        }

        bool quoted = false;
        int end = 0;
        while (end < list.Length && (quoted || list[end] != ','))
        {
            if (quoted && list[end] == '\\')
            {
                end++;
            }
            else if (list[end] == '"')
            {
                quoted = !quoted;
            }

            end++;
        }

        end = Math.Min(end, list.Length);
        ReadOnlySpan<byte> item = list[..end];
        list = list[end..];
        int equals = item.IndexOf((byte)'=');
        name = HttpSyntax.TrimWhitespace(equals < 0 ? item : item[..equals]);
        value = equals < 0 ? default : HttpSyntax.TrimWhitespace(item[(equals + 1)..]).Trim((byte)'"');
        return true;
    }

    private static bool TryParseSeconds(ReadOnlySpan<byte> text, out long seconds)
    {
        seconds = 0;
        text = HttpSyntax.TrimWhitespace(text);
        if (text.IsEmpty || text.ContainsAnyExceptInRange((byte)'0', (byte)'9'))
        {
            return false;
        }

        // RFC 9111, 1.2.2: a number that is too large is the largest one.
        seconds = Utf8Parser.TryParse(text, out long value, out _) ? Math.Min(value, int.MaxValue) : int.MaxValue;
        return true;
    }

    private static bool Is(ReadOnlySpan<byte> name, ReadOnlySpan<byte> other) => Ascii.EqualsIgnoreCase(name, other);
}
