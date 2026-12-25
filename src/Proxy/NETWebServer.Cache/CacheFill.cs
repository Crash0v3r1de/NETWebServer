using Microsoft.Win32.SafeHandles;
using NETWebServer.Core;

namespace NETWebServer.Cache;

/// <summary>
/// A response on its way into the cache. One side adds the body as fast as the server sends it, and
/// the other reads it as fast as the client takes it, so a slow client keeps nobody else waiting.
/// </summary>
public sealed class CacheFill : IDisposable
{
    /// <summary>Up to this size a body stays in memory until it is complete.</summary>
    internal const int MaxMemoryBytes = 64 * 1024;

    private const int FirstBytes = 4 * 1024;

    private enum State
    {
        Filling,

        /// <summary>The body is complete.</summary>
        Done,

        /// <summary>The rest does not go through the cache.</summary>
        Stopped,
        Failed,
    }

    private readonly CacheZone _zone;
    private readonly MemoryBudget _budget;
    private readonly long _expected;
    private readonly Lock _lock = new();
    private byte[] _memory = [];
    private long _length;
    private State _state;
    private TaskCompletionSource? _more;

    internal CacheFill(CacheZone zone, MemoryBudget budget, CacheKey key, long version, StoredResponse response, Freshness freshness, long expected, int epoch)
    {
        _zone = zone;
        _budget = budget;
        _expected = expected;
        Key = key;
        Version = version;
        Response = response;
        Freshness = freshness;
        Epoch = epoch;
    }

    internal CacheKey Key { get; }

    internal long Version { get; }

    public StoredResponse Response { get; }

    internal Freshness Freshness { get; }

    /// <summary>The number of purges when it began.</summary>
    internal int Epoch { get; }

    internal long Length => _length;

    /// <summary>The length of the body, or -1 if it is not known yet.</summary>
    public long ExpectedLength => _expected;

    internal uint Sum { get; private set; }

    /// <summary>The file, once the body is too large for memory.</summary>
    internal SafeFileHandle? File { get; private set; }

    internal string? FilePath { get; set; }

    internal ReadOnlyMemory<byte> Memory => _memory.AsMemory(0, (int)_length);

    /// <summary>
    /// Adds the next part of the body. Returns false if it cannot be stored. Then nothing of it was
    /// added, and what was added before can still be read.
    /// </summary>
    public async ValueTask<bool> TryAddAsync(ReadOnlyMemory<byte> data)
    {
        if (_length + data.Length > _zone.Options.MaxObjectBytes || (_expected >= 0 && _length + data.Length > _expected))
        {
            return false;
        }

        if (File is null && !TryKeep(data.Span))
        {
            try
            {
                await MoveToFileAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _zone.ReportFailure("a response could not be written to", e);
                return false;
            }
        }

        if (File is not null)
        {
            try
            {
                await ZoneFiles.WriteAsync(File, Response.HeadBytes + _length, data).ConfigureAwait(false);
            }
            catch (IOException e)
            {
                _zone.ReportFailure("a response could not be written to", e);
                return false;
            }
        }

        Sum = Checksum.Add(Sum, data.Span);
        Change(_state, data.Length);
        return true;
    }

    /// <summary>Whether everything that was announced has arrived.</summary>
    internal bool IsComplete => _expected < 0 || _length == _expected;

    /// <summary>Lets the reader finish.</summary>
    public void Finish() => Change(State.Done, 0);

    /// <summary>The reader gets what is there, and then the end.</summary>
    public void Stop() => Change(State.Stopped, 0);

    /// <summary>The reader fails too, because the body has no end.</summary>
    public void Fail() => Change(State.Failed, 0);

    /// <summary>Reads what is there from a position, and waits if nothing is there yet. Zero means the end.</summary>
    /// <exception cref="IOException">The body will never be complete, or the file cannot be read.</exception>
    public async ValueTask<int> ReadAsync(long position, Memory<byte> buffer)
    {
        while (true)
        {
            Task wait;
            SafeFileHandle? file;
            lock (_lock)
            {
                if (position < _length)
                {
                    buffer = buffer[..(int)Math.Min(buffer.Length, _length - position)];
                    file = File;
                    if (file is null)
                    {
                        _memory.AsMemory((int)position, buffer.Length).CopyTo(buffer);
                        return buffer.Length;
                    }

                    wait = Task.CompletedTask;
                }
                else if (_state == State.Failed)
                {
                    throw new IOException("the response is not complete");
                }
                else if (_state != State.Filling)
                {
                    return 0;
                }
                else
                {
                    file = null;
                    wait = (_more ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
            }

            if (file is not null)
            {
                return await ZoneFiles.ReadAsync(file, Response.HeadBytes + position, buffer).ConfigureAwait(false);
            }

            await wait.ConfigureAwait(false);
        }
    }

    /// <summary>Call this when neither side uses it any more. An unfinished file is deleted.</summary>
    public void Dispose()
    {
        File?.Dispose();
        if (FilePath is not null)
        {
            ZoneFiles.Delete(FilePath);
            FilePath = null;
        }

        _budget.Release(MemoryUse.Cache, _memory.Length);
        _memory = [];
        _length = 0;
    }

    private bool TryKeep(ReadOnlySpan<byte> data)
    {
        long needed = _length + data.Length;
        if (needed > MaxMemoryBytes || _expected > MaxMemoryBytes)
        {
            return false;
        }

        if (needed > _memory.Length)
        {
            long size = _expected >= 0 ? _expected : Math.Min(Math.Max(Math.Max(needed, _memory.Length * 2L), FirstBytes), MaxMemoryBytes);
            if (!_budget.TryCharge(MemoryUse.Cache, size))
            {
                return false;
            }

            byte[] larger = new byte[size];
            _memory.AsSpan(0, (int)_length).CopyTo(larger);
            int before = _memory.Length;
            lock (_lock)
            {
                _memory = larger;
            }

            _budget.Release(MemoryUse.Cache, before);
        }

        data.CopyTo(_memory.AsSpan((int)_length));
        return true;
    }

    private async ValueTask MoveToFileAsync()
    {
        string path = ZoneFiles.UnfinishedPathOf(_zone.Files.PathOf(Key, Version));
        SafeFileHandle file = ZoneFiles.Create(path, _expected < 0 ? 0 : Response.HeadBytes + _expected);
        FilePath = path;
        try
        {
            await ZoneFiles.WriteAsync(file, Response.HeadBytes, Memory).ConfigureAwait(false);
        }
        catch (IOException)
        {
            file.Dispose();
            throw;
        }

        lock (_lock)
        {
            File = file;
        }
    }

    private void Change(State state, int added)
    {
        TaskCompletionSource? more;
        lock (_lock)
        {
            _length += added;
            _state = state;
            more = _more;
            _more = null;
        }

        more?.SetResult();
    }
}
