using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NETWebServer.Core;
using NETWebServer.Logging;

namespace NETWebServer.Cache;

/// <summary>How the cache was used for a request, as in nginx's <c>$upstream_cache_status</c>.</summary>
public enum CacheStatus
{
    /// <summary>The request has nothing to do with a cache.</summary>
    None,
    Miss,
    Bypass,
    Expired,
    Stale,
    Updating,
    Revalidated,
    Hit,
}

/// <summary>Which entries a purge deletes.</summary>
public enum PurgeKind
{
    All,

    /// <summary>The key, or the part of it before the first space, is the text.</summary>
    Key,

    /// <summary>The key starts with the text.</summary>
    Prefix,

    /// <summary>The Cache-Tag header of the response has the text as one of its names.</summary>
    Tag,
}

/// <summary>How fetching a response has ended, for the requests that wait for it.</summary>
public enum FlightEnd
{
    Stored,

    /// <summary>The response must not be stored, so waiting for the next one would be useless too.</summary>
    NotStorable,

    /// <summary>Something went wrong, and somebody else may try.</summary>
    Failed,
}

/// <summary>One request that fetches a response while others wait.</summary>
public sealed class Flight
{
    internal Flight(CacheKey key, long started)
    {
        Key = key;
        Started = started;
    }

    internal CacheKey Key { get; }

    internal long Started { get; }

    internal TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Whether the content was changed by a request while it was being fetched.</summary>
    internal bool IsOutdated { get; set; }
}

/// <summary>
/// One cache: a folder with a file for each response, a list of them in memory, and a small part of
/// them completely in memory. Several configurations can use it at the same time.
/// </summary>
public sealed class CacheZone : IDisposable
{
    private const int PartCount = 32;
    private const int FirstReadBytes = 16 * 1024;

    /// <summary>How long it is remembered that a response cannot be stored.</summary>
    private const long PassMs = 5_000;

    /// <summary>The most keys of this kind in one part. Clients can make as many as they like.</summary>
    private const int MaxPasses = 256;

    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromSeconds(10);

    /// <summary>A part of the entries with its own lock.</summary>
    private sealed class Part
    {
        public readonly Lock Lock = new();
        public readonly Dictionary<CacheKey, CacheEntry> Entries = [];
        public readonly Dictionary<CacheKey, Flight> Flights = [];
        public readonly Dictionary<CacheKey, long> Passes = [];
        public readonly Dictionary<CacheKey, int> Uses = [];
        public CacheEntry? Oldest;
        public CacheEntry? Newest;

        public void Place(CacheEntry entry)
        {
            entry.Placed = entry.LastUsed;
            entry.Older = Newest;
            entry.Newer = null;
            if (Newest is null)
            {
                Oldest = entry;
            }
            else
            {
                Newest.Newer = entry;
            }

            Newest = entry;
        }

        public void Unplace(CacheEntry entry)
        {
            if (entry.Older is null)
            {
                Oldest = entry.Newer;
            }
            else
            {
                entry.Older.Newer = entry.Newer;
            }

            if (entry.Newer is null)
            {
                Newest = entry.Older;
            }
            else
            {
                entry.Newer.Older = entry.Older;
            }

            entry.Older = entry.Newer = null;
        }
    }

    private readonly MemoryBudget _budget;
    private readonly ErrorLog _log;
    private readonly long _indexBytes;
    private readonly FileStream _lockFile;
    private readonly Part[] _parts = [.. Enumerable.Range(0, PartCount).Select(_ => new Part())];
    private readonly long[] _statuses = new long[(int)CacheStatus.Hit + 1];
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Task _maintenance;

    /// <summary>Files of an earlier process have lower versions.</summary>
    private readonly long _firstVersion;

    // The options of every configuration that uses the zone. The last one counts.
    private readonly List<ZoneOptions> _users = [];

    private readonly Lock _memoryLock = new();
    private readonly LinkedList<CacheEntry> _inMemory = new();
    private long _memoryBytes;

    private volatile ZoneOptions _options;
    private volatile bool _isDisposed;
    private volatile bool _isLoaded;
    private long _count;
    private long _bytes;
    private long _evicted;
    private long _lastVersion;
    private int _epoch;

    private CacheZone(ZoneOptions options, MemoryBudget budget, ErrorLog log, FileStream lockFile)
    {
        _options = options;
        _budget = budget;
        _log = log;
        _lockFile = lockFile;
        _indexBytes = options.IndexBytes;
        Files = new ZoneFiles(options.Folder, options.Levels);
        _firstVersion = NextVersion();
        _maintenance = Task.Run(MaintainAsync);
    }

    public ZoneOptions Options => _options;

    internal ZoneFiles Files { get; }

    public long Count => Interlocked.Read(ref _count);

    public long Bytes => Interlocked.Read(ref _bytes);

    public long MemoryBytes => Interlocked.Read(ref _memoryBytes);

    public long Evicted => Interlocked.Read(ref _evicted);

    /// <summary>Whether all files from before the start are known.</summary>
    public bool IsLoaded => _isLoaded;

    /// <summary>Opens the folder. The files in it are found in the background.</summary>
    /// <exception cref="IOException">The folder cannot be used.</exception>
    public static CacheZone Open(ZoneOptions options, MemoryBudget budget, ErrorLog log)
    {
        if (!budget.TryCharge(MemoryUse.Cache, options.IndexBytes))
        {
            throw new IOException($"the memory budget has no room for the {options.IndexBytes >> 20} MB of its \"keys_zone\"");
        }

        try
        {
            ZoneFiles.CreateFolder(options.Folder);

            // Two servers would delete each other's files.
            var lockFile = new FileStream(Path.Combine(options.Folder, "cache.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
            return new CacheZone(options, budget, log, lockFile);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            budget.Release(MemoryUse.Cache, options.IndexBytes);
            throw new IOException($"the cache folder \"{options.Folder}\" cannot be used, or another server uses it: {e.Message}", e);
        }
    }

    /// <summary>A configuration begins to use the zone.</summary>
    /// <exception cref="IOException">Its settings do not fit the files that are there.</exception>
    public void Use(ZoneOptions options)
    {
        lock (_users)
        {
            if (options.Levels != _options.Levels)
            {
                throw new IOException($"the \"levels\" of the cache folder \"{options.Folder}\" can only be changed with a restart");
            }

            if (options.IndexBytes != _indexBytes)
            {
                throw new IOException($"the size of the \"keys_zone\" of the cache folder \"{options.Folder}\" can only be changed with a restart");
            }

            _users.Add(options);
            _options = options;
        }

        Wake();
    }

    /// <summary>A configuration does not use the zone any more, or was never put into use.</summary>
    public void Leave(ZoneOptions options)
    {
        lock (_users)
        {
            _users.RemoveAt(_users.FindLastIndex(o => ReferenceEquals(o, options)));
            if (_users.Count > 0)
            {
                _options = _users[^1];
            }
        }
    }

    public void Dispose()
    {
        _isDisposed = true;
        Wake();
        _maintenance.Wait();
        foreach (Part part in _parts)
        {
            foreach (CacheEntry entry in part.Entries.Values)
            {
                Forget(entry);
            }
        }

        _lockFile.Dispose();
        _wake.Dispose();
        _budget.Release(MemoryUse.Cache, _indexBytes);
    }

    // --- Finding ---

    /// <summary>Counts how a request was answered.</summary>
    public void CountRequest(CacheStatus status) => Interlocked.Increment(ref _statuses[(int)status]);

    public long CountOf(CacheStatus status) => Interlocked.Read(ref _statuses[(int)status]);

    /// <summary>Opens a stored response, whether it is fresh or not. Returns null if there is none.</summary>
    /// <param name="key">Its key.</param>
    /// <param name="text">The text that the key was made from.</param>
    public async ValueTask<CachedResponse?> OpenAsync(CacheKey key, ReadOnlyMemory<byte> text)
    {
        Part part = PartOf(key);
        CacheEntry? entry;
        lock (part.Lock)
        {
            part.Entries.TryGetValue(key, out entry);
        }

        if (entry is null)
        {
            return null;
        }

        entry.LastUsed = Environment.TickCount64;
        if (entry.Memory is { } copy)
        {
            copy.WasUsed = true;
            return copy.Response.Key.Span.SequenceEqual(text.Span) ? new CachedResponse(entry, copy.Response, entry.Freshness!, copy.Body, null) : null;
        }

        if (!entry.IsOnDisk)
        {
            // Its file could not be written, or is being written right now.
            return null;
        }

        CachedResponse? response = null;
        SafeFileHandle? file = null;
        try
        {
            file = ZoneFiles.OpenToRead(Files.PathOf(entry.Key, entry.Version));
            response = await ReadAsync(entry, file).ConfigureAwait(false);
            if (response is null)
            {
                _log.Write(LogLevel.Error, LogEvent.CacheDamaged, $"cache \"{_options.Name}\": the file {entry.Key} is damaged and was deleted");
                Remove(entry);
                return null;
            }

            return response.Response.Key.Span.SequenceEqual(text.Span) ? response : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!entry.IsRemoved)
            {
                // For example deleted by somebody.
                ReportFailure("a file could not be read from", e);
                Remove(entry);
            }

            return null;
        }
        finally
        {
            if (response is null || response.IsInMemory || !response.Response.Key.Span.SequenceEqual(text.Span))
            {
                file?.Dispose();
            }
        }
    }

    /// <summary>Reads the head, and the body too if it is small. Returns null if the file is damaged.</summary>
    private async ValueTask<CachedResponse?> ReadAsync(CacheEntry entry, SafeFileHandle file)
    {
        long length = RandomAccess.GetLength(file);
        byte[] head = await ReadHeadAsync(file, length).ConfigureAwait(false);
        StoredResponse? stored = StoredResponse.Read(head, out Freshness? freshness);
        if (stored is null || length != head.Length + stored.BodyLength)
        {
            return null;
        }

        // What is in memory is newer.
        entry.Freshness ??= freshness;
        if (stored.BodyLength <= CacheFill.MaxMemoryBytes)
        {
            byte[] body = new byte[stored.BodyLength];
            if (!await ZoneFiles.FillAsync(file, head.Length, body).ConfigureAwait(false) || Checksum.Add(0, body) != stored.BodySum)
            {
                return null;
            }

            entry.IsVerified = true;
            var copy = new MemoryCopy(stored, body);
            Remember(entry, copy);
            return new CachedResponse(entry, stored, entry.Freshness!, body, null);
        }

        if (!entry.IsVerified)
        {
            // Once after a start: the system may have stopped before everything was on the disk.
            if (!await IsIntactAsync(file, stored).ConfigureAwait(false))
            {
                return null;
            }

            entry.IsVerified = true;
        }

        return new CachedResponse(entry, stored, entry.Freshness!, default, file);
    }

    private static async ValueTask<byte[]> ReadHeadAsync(SafeFileHandle file, long length)
    {
        byte[] start = new byte[Math.Min(length, FirstReadBytes)];
        int needed = await ZoneFiles.FillAsync(file, 0, start).ConfigureAwait(false) ? StoredResponse.LengthOf(start) : 0;
        if (needed == 0 || needed > length)
        {
            return [];
        }

        if (needed <= start.Length)
        {
            return start[..needed];
        }

        byte[] head = new byte[needed];
        start.CopyTo(head, 0);
        return await ZoneFiles.FillAsync(file, start.Length, head.AsMemory(start.Length)).ConfigureAwait(false) ? head : [];
    }

    private static async ValueTask<bool> IsIntactAsync(SafeFileHandle file, StoredResponse stored)
    {
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            uint sum = 0;
            for (long position = 0; position < stored.BodyLength;)
            {
                Memory<byte> part = buffer.AsMemory(0, (int)Math.Min(64 * 1024, stored.BodyLength - position));
                if (!await ZoneFiles.FillAsync(file, stored.HeadBytes + position, part).ConfigureAwait(false))
                {
                    return false;
                }

                sum = Checksum.Add(sum, part.Span);
                position += part.Length;
            }

            return sum == stored.BodySum;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // --- Fetching once ---

    /// <summary>Counts a request for something that is not stored, and returns how many there were.</summary>
    public int CountUse(CacheKey key)
    {
        Part part = PartOf(key);
        lock (part.Lock)
        {
            if (part.Uses.Count >= Math.Max(_options.MaxEntries / PartCount, 16))
            {
                // Rare requests are what this is for, so forgetting all of them does little harm.
                part.Uses.Clear();
            }

            ref int uses = ref CollectionsMarshal.GetValueRefOrAddDefault(part.Uses, key, out _);
            return ++uses;
        }
    }

    /// <summary>
    /// Asks to be the one who fetches a response. If somebody else does already, <paramref name="other"/>
    /// is what to wait for. If that is null too, the response cannot be stored anyway.
    /// </summary>
    /// <param name="key">What to fetch.</param>
    /// <param name="maxAgeMs">After this time the one who fetches it has lost the right to be the only one.</param>
    /// <param name="other">Receives the one who fetches it.</param>
    public Flight? TryBegin(CacheKey key, long maxAgeMs, out Flight? other)
    {
        other = null;
        long now = Environment.TickCount64;
        Part part = PartOf(key);
        lock (part.Lock)
        {
            if (part.Passes.TryGetValue(key, out long until))
            {
                if (now < until)
                {
                    return null;
                }

                part.Passes.Remove(key);
            }

            if (part.Flights.TryGetValue(key, out Flight? running) && now - running.Started < maxAgeMs)
            {
                other = running;
                return null;
            }

            return part.Flights[key] = new Flight(key, now);
        }
    }

    /// <summary>Waits until a response was fetched. Returns false if it takes too long.</summary>
    public static async ValueTask<bool> WaitAsync(Flight flight, long timeoutMs)
    {
        if (timeoutMs > 0)
        {
            await flight.Ended.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        return flight.Ended.Task.IsCompleted;
    }

    /// <summary>Lets the waiting requests go on. Only the first call counts.</summary>
    public void End(Flight flight, FlightEnd end)
    {
        Part part = PartOf(flight.Key);
        lock (part.Lock)
        {
            if (part.Flights.TryGetValue(flight.Key, out Flight? running) && running == flight)
            {
                part.Flights.Remove(flight.Key);
                if (end == FlightEnd.NotStorable)
                {
                    if (part.Passes.Count >= MaxPasses)
                    {
                        part.Passes.Clear();
                    }

                    part.Passes[flight.Key] = Environment.TickCount64 + PassMs;
                }
            }
        }

        flight.Ended.TrySetResult();
    }

    // --- Storing ---

    /// <summary>Begins to store a response. Returns null if it is too large.</summary>
    /// <param name="key">Its key.</param>
    /// <param name="response">Everything but the body.</param>
    /// <param name="freshness">How long it may be used.</param>
    /// <param name="length">The length of the body, or -1.</param>
    public CacheFill? TryFill(CacheKey key, StoredResponse response, Freshness freshness, long length) =>
        length > _options.MaxObjectBytes || response.HeadBytes > StoredResponse.MaxHeadBytes
            ? null
            : new CacheFill(this, _budget, key, NextVersion(), response, freshness, length, Volatile.Read(ref _epoch));

    /// <summary>Puts a complete response into the cache and ends the flight. Returns whether it is stored.</summary>
    public async ValueTask<bool> CommitAsync(CacheFill fill, Flight? flight)
    {
        if (!fill.IsComplete)
        {
            fill.Fail();
            return false;
        }

        fill.Finish();
        StoredResponse response = fill.Response.WithBody(fill.Length, fill.Sum);
        var entry = new CacheEntry(fill.Key, fill.Version)
        {
            Freshness = fill.Freshness,
            FileBytes = response.HeadBytes + response.BodyLength,
            LastUsed = Environment.TickCount64,
            IsVerified = true,
        };
        bool isInserted = false;
        if (fill.File is null)
        {
            var copy = new MemoryCopy(response, fill.Memory.ToArray());
            if (Remember(entry, copy))
            {
                // The others need not wait for the disk.
                isInserted = true;
                if (!Insert(entry, fill.Epoch, flight))
                {
                    Forget(entry);
                    return false;
                }

                EndStored(flight);
            }
        }

        string path = Files.PathOf(entry.Key, entry.Version);
        try
        {
            SafeFileHandle file = fill.File ?? ZoneFiles.Create(fill.FilePath = ZoneFiles.UnfinishedPathOf(path), 0);
            try
            {
                await ZoneFiles.WriteAsync(file, 0, response.Write(entry.Freshness)).ConfigureAwait(false);
                if (fill.File is null)
                {
                    await ZoneFiles.WriteAsync(file, response.HeadBytes, fill.Memory).ConfigureAwait(false);
                }
            }
            finally
            {
                if (fill.File is null)
                {
                    file.Dispose();
                }
            }

            File.Move(fill.FilePath!, path);
            fill.FilePath = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ReportFailure("a response could not be written to", e);
            return isInserted;
        }

        entry.IsOnDisk = true;
        if (isInserted)
        {
            if (entry.IsRemoved)
            {
                ZoneFiles.Delete(path);
            }

            return true;
        }

        if (!Insert(entry, fill.Epoch, flight))
        {
            ZoneFiles.Delete(path);
            return false;
        }

        EndStored(flight);
        return true;
    }

    private void EndStored(Flight? flight)
    {
        if (flight is not null)
        {
            End(flight, FlightEnd.Stored);
        }
    }

    /// <summary>Stores the list that leads to the variants of a response.</summary>
    /// <param name="text">The text of the main key.</param>
    /// <param name="vary">The names of the headers.</param>
    /// <param name="id">What makes the list unique.</param>
    /// <param name="freshness">That of the first variant.</param>
    public async ValueTask StoreVariantListAsync(ReadOnlyMemory<byte> text, ReadOnlyMemory<byte> vary, ReadOnlyMemory<byte> id, Freshness freshness)
    {
        var list = new StoredResponse { Status = 0, Key = text, Vary = vary, ETag = id };
        if (TryFill(CacheKey.Of(text.Span), list, freshness, 0) is { } fill)
        {
            using (fill)
            {
                await CommitAsync(fill, null).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The server says that a stored response is still valid.</summary>
    public async ValueTask RenewAsync(CachedResponse response, Freshness freshness)
    {
        response.Freshness = freshness;
        CacheEntry entry = response.Entry;
        entry.Freshness = freshness;
        if (!entry.IsOnDisk || entry.IsRemoved)
        {
            return;
        }

        try
        {
            using SafeFileHandle file = File.OpenHandle(
                Files.PathOf(entry.Key, entry.Version), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
            byte[] start = new byte[StoredResponse.FreshnessBytes];
            StoredResponse.WriteFreshness(start, freshness);
            await ZoneFiles.WriteAsync(file, 0, start).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Only a restart would notice.
            if (!entry.IsRemoved)
            {
                ReportFailure("a file could not be changed in", e);
            }
        }
    }

    /// <summary>The same, but with other headers. The body is copied, because the head of a file cannot grow.</summary>
    /// <returns>Whether the new form is stored. The given response has it in every case.</returns>
    public async ValueTask<bool> ReplaceAsync(CachedResponse old, StoredResponse response, Freshness freshness, Flight? flight)
    {
        long length = old.Response.BodyLength;
        old.Response = response.WithBody(length, old.Response.BodySum);
        old.Freshness = freshness;
        using CacheFill? fill = TryFill(old.Key, response, freshness, length);
        if (fill is null)
        {
            return false;
        }

        if (old.IsInMemory)
        {
            return await fill.TryAddAsync(old.Body).ConfigureAwait(false) && await CommitAsync(fill, flight).ConfigureAwait(false);
        }

        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            for (long position = 0; position < length;)
            {
                int count = await old.ReadAsync(position, buffer).ConfigureAwait(false);
                if (count == 0 || !await fill.TryAddAsync(buffer.AsMemory(0, count)).ConfigureAwait(false))
                {
                    return false;
                }

                position += count;
            }
        }
        catch (IOException e)
        {
            ReportFailure("a file could not be read from", e);
            return false;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }

        // The file may have been damaged since it was checked.
        return fill.Sum == old.Response.BodySum && await CommitAsync(fill, flight).ConfigureAwait(false);
    }

    /// <summary>Deletes a response, also if it is just being fetched.</summary>
    public void Invalidate(CacheKey key)
    {
        Part part = PartOf(key);
        CacheEntry? entry;
        lock (part.Lock)
        {
            part.Entries.TryGetValue(key, out entry);
            if (part.Flights.TryGetValue(key, out Flight? flight))
            {
                flight.IsOutdated = true;
            }
        }

        if (entry is not null)
        {
            Remove(entry);
        }
    }

    /// <summary>Deletes every entry that fits, and returns how many there were. What is being fetched now is not stored.</summary>
    /// <remarks>It may read the start of every file, so do not call it from a thread that must not wait.</remarks>
    public long Purge(PurgeKind kind, ReadOnlySpan<byte> text)
    {
        Interlocked.Increment(ref _epoch);
        byte[] tag = [(byte)' ', .. text, (byte)' '];
        long purged = 0;
        foreach (Part part in _parts)
        {
            CacheEntry[] entries;
            lock (part.Lock)
            {
                entries = [.. part.Entries.Values];
            }

            foreach (CacheEntry entry in entries)
            {
                if (kind != PurgeKind.All && !entry.IsRemoved)
                {
                    StoredResponse? response = entry.Memory?.Response ?? ReadResponse(entry);
                    ReadOnlySpan<byte> key = response is null ? default : response.Key.Span;
                    bool fits = response is null || kind switch
                    {
                        PurgeKind.Key => key.SequenceEqual(text) || (key.StartsWith(text) && key[text.Length] == ' '),
                        PurgeKind.Prefix => key.StartsWith(text),
                        _ => response.Tags.Span.IndexOf(tag) >= 0,
                    };
                    if (!fits)
                    {
                        continue;
                    }
                }

                if (Remove(entry))
                {
                    purged++;
                }
            }
        }

        return purged;
    }

    private StoredResponse? ReadResponse(CacheEntry entry)
    {
        try
        {
            using SafeFileHandle file = File.OpenHandle(Files.PathOf(entry.Key, entry.Version), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            byte[] start = new byte[Math.Min(RandomAccess.GetLength(file), StoredResponse.MaxHeadBytes)];
            int count = RandomAccess.Read(file, start, 0);
            int length = StoredResponse.LengthOf(start.AsSpan(0, count));
            return length == 0 || length > count ? null : StoredResponse.Read(start.AsMemory(0, length), out _);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal void ReportFailure(string what, Exception e) =>
        _log.Write(LogLevel.Error, LogEvent.CacheFailed, $"{what} the cache \"{_options.Name}\": {e.Message}");

    // --- The list of entries ---

    private Part PartOf(CacheKey key) => _parts[key.PartOf(PartCount)];

    private long NextVersion()
    {
        while (true)
        {
            long last = Interlocked.Read(ref _lastVersion);
            long next = Math.Max(DateTime.UtcNow.Ticks, last + 1);
            if (Interlocked.CompareExchange(ref _lastVersion, next, last) == last)
            {
                return next;
            }
        }
    }

    /// <summary>Adds an entry and replaces an older one with the same key. Returns false if it is outdated already.</summary>
    private bool Insert(CacheEntry entry, int epoch, Flight? flight)
    {
        Part part = PartOf(entry.Key);
        CacheEntry? old;
        CacheEntry? evicted = null;
        lock (part.Lock)
        {
            if (Volatile.Read(ref _epoch) != epoch || flight is { IsOutdated: true })
            {
                return false;
            }

            if (part.Entries.TryGetValue(entry.Key, out old))
            {
                if (old.Version >= entry.Version)
                {
                    return false;
                }

                Take(part, old);
            }
            else if (part.Entries.Count >= Math.Max(_options.MaxEntries / PartCount, 1) && FindUnused(part) is { } unused)
            {
                Take(part, evicted = unused);
            }

            part.Entries.Add(entry.Key, entry);
            part.Uses.Remove(entry.Key);
            part.Passes.Remove(entry.Key);
            part.Place(entry);
            Interlocked.Increment(ref _count);
            Interlocked.Add(ref _bytes, entry.FileBytes);
        }

        if (evicted is not null)
        {
            Interlocked.Increment(ref _evicted);
            Clean(evicted);
        }

        if (old is not null)
        {
            Clean(old);
        }

        if (_options.MaxBytes > 0 && Bytes > _options.MaxBytes)
        {
            Wake();
        }

        return true;
    }

    /// <summary>Takes an entry out of the zone. Returns false if somebody else did.</summary>
    private bool Remove(CacheEntry entry)
    {
        Part part = PartOf(entry.Key);
        lock (part.Lock)
        {
            if (entry.IsRemoved)
            {
                return false;
            }

            Take(part, entry);
        }

        Clean(entry);
        return true;
    }

    /// <summary>Call this with the lock, and <see cref="Clean"/> after it.</summary>
    private void Take(Part part, CacheEntry entry)
    {
        entry.IsRemoved = true;
        part.Entries.Remove(entry.Key);
        part.Unplace(entry);
        Interlocked.Decrement(ref _count);
        Interlocked.Add(ref _bytes, -entry.FileBytes);
    }

    private void Clean(CacheEntry entry)
    {
        Forget(entry);
        if (entry.IsOnDisk && ZoneFiles.Delete(Files.PathOf(entry.Key, entry.Version)) is { } problem)
        {
            _log.Write(LogLevel.Error, LogEvent.CacheFailed, $"cache \"{_options.Name}\": the file {entry.Key} could not be deleted: {problem}");
        }
    }

    /// <summary>The entry of a part that was not used for the longest time. Call this with the lock.</summary>
    private static CacheEntry? FindUnused(Part part)
    {
        for (int i = part.Entries.Count; i > 0 && part.Oldest is { } oldest; i--)
        {
            if (oldest.LastUsed <= oldest.Placed)
            {
                return oldest;
            }

            // Used since it got this place.
            part.Unplace(oldest);
            part.Place(oldest);
        }

        return part.Oldest;
    }

    // --- Memory for small responses ---

    /// <summary>Keeps a copy in memory if there is room or others were not used lately.</summary>
    private bool Remember(CacheEntry entry, MemoryCopy copy)
    {
        long limit = _budget.Pressure == MemoryPressure.Normal ? _options.MemoryBytes : 0;
        lock (_memoryLock)
        {
            if (entry.IsRemoved || entry.Memory is not null || copy.Bytes > limit / 4)
            {
                return entry.Memory is not null;
            }

            MakeRoom(limit - copy.Bytes);
            if (!_budget.TryCharge(MemoryUse.Cache, copy.Bytes))
            {
                return false;
            }

            _memoryBytes += copy.Bytes;
            entry.Memory = copy;
            entry.MemoryPlace = _inMemory.AddLast(entry);
            return true;
        }
    }

    private void Forget(CacheEntry entry)
    {
        lock (_memoryLock)
        {
            if (entry.MemoryPlace is { } place)
            {
                _inMemory.Remove(place);
                entry.MemoryPlace = null;
                long bytes = entry.Memory!.Bytes;
                entry.Memory = null;
                _memoryBytes -= bytes;
                _budget.Release(MemoryUse.Cache, bytes);
            }
        }
    }

    /// <summary>Call this with the lock.</summary>
    private void MakeRoom(long limit)
    {
        // Everything gets one more chance if it was used.
        int chances = _inMemory.Count;
        while (_memoryBytes > limit && _inMemory.First is { } first)
        {
            if (first.Value.Memory!.WasUsed && chances-- > 0)
            {
                first.Value.Memory.WasUsed = false;
                _inMemory.RemoveFirst();
                _inMemory.AddLast(first);
                continue;
            }

            Forget(first.Value);
        }
    }

    // --- Maintenance ---

    private void Wake()
    {
        lock (_wake)
        {
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
    }

    private async Task MaintainAsync()
    {
        try
        {
            Load();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ReportFailure("the files could not be listed of", e);
        }

        _isLoaded = true;
        while (!_isDisposed)
        {
            try
            {
                RemoveInactive();
                RemoveSurplus();
            }
            catch (Exception e)
            {
                _log.Write(LogLevel.Critical, LogEvent.UnhandledError, $"the maintenance of the cache \"{_options.Name}\" failed", e);
            }

            await _wake.WaitAsync(MaintenanceInterval).ConfigureAwait(false);
        }
    }

    private void Load()
    {
        long found = 0;
        foreach ((CacheKey key, long version, long bytes) in Files.All(_firstVersion))
        {
            if (_isDisposed)
            {
                return;
            }

            var entry = new CacheEntry(key, version) { FileBytes = bytes, LastUsed = Environment.TickCount64, IsOnDisk = true };
            if (Insert(entry, Volatile.Read(ref _epoch), null))
            {
                found++;
            }
            else
            {
                Part part = PartOf(key);
                bool isKnown;
                lock (part.Lock)
                {
                    isKnown = part.Entries.TryGetValue(key, out CacheEntry? current) && current.Version == version;
                }

                if (!isKnown)
                {
                    ZoneFiles.Delete(Files.PathOf(key, version));
                }
            }
        }

        if (found > 0)
        {
            _log.Write(LogLevel.Notice, LogEvent.CacheLoaded, $"cache \"{_options.Name}\": found {found} responses, {Bytes >> 20} MB");
        }
    }

    private void RemoveInactive()
    {
        long limit = _options.InactiveSeconds * 1000;
        foreach (Part part in _parts)
        {
            while (!_isDisposed)
            {
                CacheEntry? unused;
                lock (part.Lock)
                {
                    unused = FindUnused(part);
                    if (unused is null || Environment.TickCount64 - unused.LastUsed <= limit)
                    {
                        break;
                    }

                    Take(part, unused);
                }

                Clean(unused);
            }
        }

        if (_budget.Pressure != MemoryPressure.Normal)
        {
            lock (_memoryLock)
            {
                MakeRoom(0);
            }
        }
    }

    private void RemoveSurplus()
    {
        while (!_isDisposed && _options.MaxBytes > 0 && Bytes > _options.MaxBytes && RemoveOldest())
        {
        }

        while (!_isDisposed && _options.MinFreeBytes > 0 && Files.FreeBytes < _options.MinFreeBytes)
        {
            // Asking the disk is slow, so a few at a time.
            int i = 0;
            while (i < 100 && RemoveOldest())
            {
                i++;
            }

            if (i == 0)
            {
                return;
            }
        }
    }

    /// <summary>Removes the entry of all parts that was not used for the longest time.</summary>
    private bool RemoveOldest()
    {
        CacheEntry? oldest = null;
        foreach (Part part in _parts)
        {
            lock (part.Lock)
            {
                if (FindUnused(part) is { } unused && (oldest is null || unused.LastUsed < oldest.LastUsed))
                {
                    oldest = unused;
                }
            }
        }

        if (oldest is null)
        {
            return false;
        }

        if (Remove(oldest))
        {
            Interlocked.Increment(ref _evicted);
        }

        return true;
    }
}
