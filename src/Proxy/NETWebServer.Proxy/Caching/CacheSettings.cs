using NETWebServer.Cache;
using NETWebServer.Http;

namespace NETWebServer.Proxy;

/// <summary>When an old response is sent instead of an error.</summary>
[Flags]
internal enum UseStale
{
    None = 0,
    Error = 1,
    Timeout = 2,
    InvalidHeader = 4,
    Http500 = 8,
    Http502 = 16,
    Http503 = 32,
    Http504 = 64,
    Http403 = 128,
    Http404 = 256,
    Http429 = 512,

    /// <summary>Also while another request fetches a new one.</summary>
    Updating = 1024,
}

/// <summary>How a location uses a cache. Never changes after it is built.</summary>
internal sealed class CacheSettings
{
    public required ZoneUse Zone { get; init; }

    /// <summary>What makes a response unique, or null for the usual key.</summary>
    public ValueTemplate? Key { get; init; }

    /// <summary>Seconds for each status, for responses that do not say themselves how long they may be used. Zero stands for every other status.</summary>
    public required IReadOnlyDictionary<int, long> Valid { get; init; }

    public int MinUses { get; init; }

    public UseStale UseStale { get; init; }

    /// <summary>Whether only one request at a time fetches a response.</summary>
    public bool Lock { get; init; }

    /// <summary>How long the others wait for it.</summary>
    public long LockTimeoutMs { get; init; }

    /// <summary>After this time the next request may try as well.</summary>
    public long LockAgeMs { get; init; }

    /// <summary>If one of these has a value, the request goes to the server.</summary>
    public required ValueTemplate[] Bypass { get; init; }

    /// <summary>If one of these has a value, the response is not stored.</summary>
    public required ValueTemplate[] NoStore { get; init; }

    public bool BackgroundUpdate { get; init; }

    /// <summary>Whether the server is asked if an old response is still valid, instead of for a new one.</summary>
    public bool Revalidate { get; init; }

    /// <summary>Whether HEAD is sent on as GET, so that the response can be stored.</summary>
    public bool ConvertHead { get; init; }

    /// <summary>Headers of the response that do not count.</summary>
    public IgnoredHeaders Ignored { get; init; }

    public long? ValidFor(int status) => Valid.TryGetValue(status, out long seconds) || Valid.TryGetValue(0, out seconds) ? seconds : null;
}
