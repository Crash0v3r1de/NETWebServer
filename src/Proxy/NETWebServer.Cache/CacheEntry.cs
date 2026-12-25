namespace NETWebServer.Cache;

/// <summary>What is kept in memory about one stored response. The part of the zone that it belongs to protects all fields.</summary>
internal sealed class CacheEntry(CacheKey key, long version)
{
    public readonly CacheKey Key = key;

    /// <summary>Part of the file's name, so that a new response never writes to a file that somebody is still reading.</summary>
    public readonly long Version = version;

    /// <summary>The entries in the order in which they were last looked at for eviction. The oldest is first.</summary>
    public CacheEntry? Older;
    public CacheEntry? Newer;

    private long _lastUsed;

    /// <summary>When it was last used, in milliseconds since the system started. It is set without a lock.</summary>
    public long LastUsed
    {
        get => Volatile.Read(ref _lastUsed);
        set => Volatile.Write(ref _lastUsed, value);
    }

    /// <summary><see cref="LastUsed"/> at the time it got its place in the order.</summary>
    public long Placed;

    /// <summary>Its place among the entries that are kept in memory, or null.</summary>
    public LinkedListNode<CacheEntry>? MemoryPlace;

    /// <summary>Head and body, if they are kept in memory.</summary>
    public volatile MemoryCopy? Memory;

    /// <summary>Null until the file was read for the first time after a start.</summary>
    public volatile Freshness? Freshness;

    /// <summary>The size of the file, or what it will be.</summary>
    public long FileBytes;

    /// <summary>Whether the file is complete.</summary>
    public volatile bool IsOnDisk;

    /// <summary>Whether this process has written the file or checked all of it.</summary>
    public volatile bool IsVerified;

    /// <summary>Whether it was taken out of the zone. Whoever finds this after writing the file deletes it.</summary>
    public volatile bool IsRemoved;
}

/// <summary>A complete response in memory. It never changes.</summary>
internal sealed class MemoryCopy(StoredResponse response, ReadOnlyMemory<byte> body)
{
    public readonly StoredResponse Response = response;
    public readonly ReadOnlyMemory<byte> Body = body;

    public long Bytes => Response.HeadBytes + Body.Length + 200;

    /// <summary>Set by every use, and cleared when it is passed over for eviction.</summary>
    public volatile bool WasUsed;
}
