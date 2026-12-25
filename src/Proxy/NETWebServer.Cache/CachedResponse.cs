using Microsoft.Win32.SafeHandles;

namespace NETWebServer.Cache;

/// <summary>A response from the cache, ready to be sent. It stays readable while it is open, even if the entry is deleted.</summary>
public sealed class CachedResponse : IDisposable
{
    private readonly SafeFileHandle? _file;
    private readonly long _bodyStart;

    internal CachedResponse(CacheEntry entry, StoredResponse response, Freshness freshness, ReadOnlyMemory<byte> body, SafeFileHandle? file)
    {
        Entry = entry;
        Response = response;
        Freshness = freshness;
        Body = body;
        _file = file;
        _bodyStart = response.HeadBytes;
    }

    internal CacheEntry Entry { get; }

    public CacheKey Key => Entry.Key;

    public StoredResponse Response { get; internal set; }

    public Freshness Freshness { get; internal set; }

    /// <summary>Whether <see cref="Body"/> has the content. Otherwise it is read with <see cref="ReadAsync"/>.</summary>
    public bool IsInMemory => _file is null;

    public ReadOnlyMemory<byte> Body { get; }

    /// <summary>Reads part of the body from the file.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public ValueTask<int> ReadAsync(long position, Memory<byte> buffer) => ZoneFiles.ReadAsync(_file!, _bodyStart + position, buffer);

    public void Dispose() => _file?.Dispose();
}
