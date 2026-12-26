using NETWebServer.Core;

namespace NETWebServer.Logging;

/// <summary>What a log does when its buffers are full because the disk is too slow.</summary>
public enum LogOverflow
{
    /// <summary>Leave the entry out and count it. Requests are never delayed.</summary>
    Drop,

    /// <summary>Make the caller wait. Nothing is left out.</summary>
    Wait,
}

/// <summary>Owns the one thread that writes every log to disk.</summary>
public sealed class LogPump : IDisposable
{
    private const int BatchDelayMs = 100;

    // Replaced as a whole on every change, so reading it needs no lock and no copy.
    private readonly Lock _channelsLock = new();
    private volatile LogChannel[] _channels = [];
    private readonly AutoResetEvent _hasData = new(false);
    private readonly ManualResetEventSlim _urgent = new(false);
    private readonly Thread _thread;
    private readonly MemoryBudget? _budget;
    private volatile bool _stopping;

    public LogPump(MemoryBudget? budget = null)
    {
        _budget = budget;
        // It does little, but must not wait for its turn while requests use every processor. Linux ignores this.
        _thread = new Thread(Run) { IsBackground = true, Name = "nws-log", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Called on the log thread when an output fails. It must not write to the failing log.</summary>
    public Action<LogChannel, Exception>? OnWriteFailed { get; set; }

    /// <summary>
    /// Creates a log. The pump owns the output and closes it. The buffers are reserved now, so that
    /// clients cannot use up the memory that is needed to log what they did.
    /// </summary>
    /// <exception cref="IOException">The memory budget is too small.</exception>
    /// <param name="output">Where the entries go.</param>
    /// <param name="overflow">What to do when the buffers are full.</param>
    /// <param name="stripes">More stripes reduce waiting between threads, but entries may be slightly out of order.</param>
    /// <param name="immediate">Write as soon as possible instead of collecting entries for a moment.</param>
    public LogChannel Open(LogOutput output, LogOverflow overflow, int stripes = 1, bool immediate = false)
    {
        var channel = new LogChannel(this, output, overflow, stripes, immediate, _budget);
        lock (_channelsLock)
        {
            _channels = [.. _channels, channel];
        }

        return channel;
    }

    /// <summary>Writes what is left in a log and closes it.</summary>
    public void Close(LogChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        lock (_channelsLock)
        {
            LogChannel[] others = [.. _channels.Where(c => c != channel)];
            if (others.Length == _channels.Length)
            {
                return;
            }

            _channels = others;
        }

        channel.Finish();
    }

    /// <summary>Reopens every log file.</summary>
    public void Reopen()
    {
        foreach (LogChannel channel in _channels)
        {
            channel.RequestReopen();
        }

        Signal(urgent: true);
    }

    /// <summary>Writes everything and stops the thread.</summary>
    public void Dispose()
    {
        if (_stopping)
        {
            return;
        }

        _stopping = true;
        Signal(urgent: true);
        if (Thread.CurrentThread != _thread)
        {
            _thread.Join();
        }

        // The error log was opened first and closes last, so it can report trouble with the others.
        foreach (LogChannel channel in _channels.Reverse())
        {
            Close(channel);
        }

        // The events are left to the garbage collector: a late writer may still signal them.
    }

    internal void Signal(bool urgent)
    {
        if (urgent)
        {
            _urgent.Set();
        }

        _hasData.Set();
    }

    internal void Failed(LogChannel channel, Exception error) => OnWriteFailed?.Invoke(channel, error);

    private void Run()
    {
        // The thread sleeps while nothing is logged, so an idle server does no work.
        bool waiting = false;
        while (!_stopping)
        {
            _hasData.WaitOne(waiting ? LogChannel.RetryMs : Timeout.Infinite);
            _urgent.Wait(BatchDelayMs);
            _urgent.Reset();
            waiting = false;
            foreach (LogChannel channel in _channels)
            {
                waiting |= !channel.Drain();
            }
        }
    }
}

/// <summary>One log. Any thread may write to it without touching the disk.</summary>
public sealed class LogChannel
{
    public const int ChunkBytes = 64 * 1024;

    /// <summary>The longest entry. Longer ones are cut off.</summary>
    public const int MaxEntryBytes = 32 * 1024;

    /// <summary>
    /// How much more a log may keep in memory while the disk is busy, for example during a virus
    /// scan. Used only while it is needed, and not when the server's memory is short.
    /// </summary>
    public const int MaxExtraBytes = 8 * 1024 * 1024;

    /// <summary>How long to wait before writing to a failed output again.</summary>
    internal const int RetryMs = 1000;

    private readonly LogPump _pump;
    private readonly LogOutput _output;
    private volatile LogOverflow _overflow;
    private readonly bool _immediate;
    private readonly MemoryBudget? _budget;
    private readonly Stripe[] _stripes;
    private readonly Lock _outputLock = new();
    private long _dropped;
    private int _extraChunks;
    private long _failedWrites;
    private volatile bool _reopen;
    private volatile bool _closed;

    // Used only while holding the output lock. A stripe whose write stopped half way goes first
    // when the output works again, because the rest of its entry must follow directly.
    private Stripe? _unfinished;
    private bool _failing;
    private long _retryAt;

    internal LogChannel(LogPump pump, LogOutput output, LogOverflow overflow, int stripes, bool immediate, MemoryBudget? budget)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(stripes, 1);
        _pump = pump;
        _output = output;
        _overflow = overflow;
        _immediate = immediate;
        _budget = budget;
        _stripes = new Stripe[stripes];
        for (int i = 0; i < stripes; i++)
        {
            _stripes[i] = new Stripe();
        }

        if (!_stripes[0].Prepare(budget))
        {
            output.Dispose();
            throw new IOException($"memory_budget is too small for the buffers of \"{output.Name}\"");
        }

        output.Problem = e => pump.Failed(this, e);
    }

    public string Name => _output.Name;

    public LogOverflow Overflow => _overflow;

    /// <summary>Changes the settings of an open log, for example after a reload.</summary>
    public void Change(LogOverflow overflow, LogRotation? rotation)
    {
        _overflow = overflow;
        lock (_outputLock)
        {
            _output.Rotate(rotation);
        }
    }

    /// <summary>Entries left out because the buffers were full or the log was closed.</summary>
    public long Dropped => Volatile.Read(ref _dropped);

    /// <summary>Failed attempts to write, for example because the disk was full. The entries are kept and tried again.</summary>
    public long FailedWrites => Volatile.Read(ref _failedWrites);

    /// <summary>Adds one entry, which must include its line break. Returns false if it was dropped.</summary>
    public bool Write(ReadOnlySpan<byte> entry)
    {
        if (entry.Length > MaxEntryBytes)
        {
            entry = entry[..MaxEntryBytes];
        }

        Stripe stripe = _stripes.Length == 1 ? _stripes[0] : _stripes[Thread.GetCurrentProcessorId() % _stripes.Length];
        bool wasEmpty;
        bool full = false;
        Monitor.Enter(stripe);
        if (!_closed && !stripe.Prepare(_budget))
        {
            // Memory is short. The first stripe always has its buffers.
            Monitor.Exit(stripe);
            stripe = _stripes[0];
            Monitor.Enter(stripe);
        }

        try
        {
            while (true)
            {
                if (_closed)
                {
                    Interlocked.Increment(ref _dropped);
                    return false;
                }

                if (stripe.Used + entry.Length <= ChunkBytes)
                {
                    break;
                }

                full = true;
                if (stripe.FullLength == 0)
                {
                    stripe.Swap();
                    break;
                }

                if (TryAddChunk())
                {
                    stripe.Queue();
                    break;
                }

                if (_overflow == LogOverflow.Drop)
                {
                    Interlocked.Increment(ref _dropped);
                    _pump.Signal(urgent: true);
                    return false;
                }

                _pump.Signal(urgent: true);
                Monitor.Wait(stripe);
            }

            wasEmpty = stripe.Used == 0;
            entry.CopyTo(stripe.Active.AsSpan(stripe.Used));
            stripe.Used += entry.Length;
        }
        finally
        {
            Monitor.Exit(stripe);
        }

        if (wasEmpty || full)
        {
            _pump.Signal(urgent: full || _immediate);
        }

        return true;
    }

    private bool TryAddChunk()
    {
        if (Interlocked.Increment(ref _extraChunks) <= MaxExtraBytes / ChunkBytes
            && (_budget is null || (_budget.Pressure == MemoryPressure.Normal && _budget.TryCharge(MemoryUse.Logging, ChunkBytes))))
        {
            return true;
        }

        Interlocked.Decrement(ref _extraChunks);
        return false;
    }

    private void RemoveChunks(int count)
    {
        Interlocked.Add(ref _extraChunks, -count);
        _budget?.Release(MemoryUse.Logging, (long)count * ChunkBytes);
    }

    internal void RequestReopen() => _reopen = true;

    /// <summary>Writes what is waiting. Returns false if the output failed and must be tried again.</summary>
    internal bool Drain(bool last = false)
    {
        lock (_outputLock)
        {
            if (_reopen)
            {
                // Finish a half-written entry in the old file if that is possible. If not, go on:
                // reopening may be what frees the full disk.
                if (_unfinished is not null)
                {
                    DrainStripe(_unfinished);
                }

                _reopen = false;
                _retryAt = 0;
                Try(_output.Reopen);
            }

            if (!last && Environment.TickCount64 < _retryAt)
            {
                return false;
            }

            if (_unfinished is not null && !DrainStripe(_unfinished))
            {
                return false;
            }

            foreach (Stripe stripe in _stripes)
            {
                if (!DrainStripe(stripe))
                {
                    return false;
                }
            }

            return true;
        }
    }

    internal void Finish()
    {
        _closed = true;
        foreach (Stripe stripe in _stripes)
        {
            lock (stripe)
            {
                Monitor.PulseAll(stripe);
            }
        }

        lock (_outputLock)
        {
            Drain(last: true);
            long lost = 0;
            foreach (Stripe stripe in _stripes)
            {
                lock (stripe)
                {
                    lost += stripe.CountEntries();
                    RemoveChunks(stripe.Waiting.Count);
                    stripe.Release(_budget);
                }
            }

            Try(_output.Dispose);
            if (lost > 0)
            {
                Interlocked.Add(ref _dropped, lost);
                _pump.Failed(this, new IOException($"{lost} entries could not be written before the log was closed and are lost"));
            }
        }
    }

    private bool DrainStripe(Stripe stripe)
    {
        // Only what is there now: the waiting chunks and the one being filled. A busy log would
        // otherwise keep this thread for ever, and no other log would be written.
        int rounds = 0;
        for (int round = 0; ; round++)
        {
            ReadOnlySpan<byte> chunk;
            lock (stripe)
            {
                if (round == 0)
                {
                    rounds = 2 + stripe.Waiting.Count;
                }

                if (round == rounds && !_closed)
                {
                    if (stripe.Used + stripe.FullLength + stripe.Waiting.Count > 0)
                    {
                        _pump.Signal(urgent: stripe.FullLength + stripe.Waiting.Count > 0);
                    }

                    return true;
                }

                if (stripe.FullLength == 0 && stripe.TakeWaiting())
                {
                    RemoveChunks(1);
                }

                if (stripe.FullLength == 0)
                {
                    if (stripe.Used == 0)
                    {
                        return true;
                    }

                    stripe.Swap();
                }

                chunk = stripe.Full.AsSpan(stripe.FullStart, stripe.FullLength - stripe.FullStart);
            }

            // Written outside the stripe's lock: requests keep filling the other chunk meanwhile.
            try
            {
                _output.Write(chunk);
                _failing = false;
                _unfinished = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                // Keep the rest and go on from there later. New entries wait or are dropped, as chosen.
                stripe.FullStart += Math.Clamp(_output.Written, 0, chunk.Length);
                _unfinished = stripe;
                _retryAt = Environment.TickCount64 + RetryMs;
                Interlocked.Increment(ref _failedWrites);
                if (!_failing)
                {
                    _failing = true;
                    _pump.Failed(this, e);
                }

                return false;
            }

            lock (stripe)
            {
                stripe.FullStart = 0;
                stripe.FullLength = 0;
                Monitor.PulseAll(stripe);
            }
        }
    }

    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            Interlocked.Increment(ref _failedWrites);
            _pump.Failed(this, e);
        }
    }

    private sealed class Stripe
    {
        public byte[]? Active;
        public int Used;

        /// <summary>The chunk that waits for the log thread. It is free when its length is zero.</summary>
        public byte[]? Full;
        public int FullLength;

        /// <summary>Where to go on after a write that stored only a part.</summary>
        public int FullStart;

        /// <summary>More full chunks, while the log thread is behind. They follow <see cref="Full"/>.</summary>
        public readonly Queue<(byte[] Chunk, int Length)> Waiting = new();

        /// <summary>Creates the chunks on first use, so unused stripes cost nothing.</summary>
        public bool Prepare(MemoryBudget? budget)
        {
            if (Active is not null)
            {
                return true;
            }

            if (budget is not null && !budget.TryCharge(MemoryUse.Logging, 2 * ChunkBytes))
            {
                return false;
            }

            Active = GC.AllocateUninitializedArray<byte>(ChunkBytes);
            Full = GC.AllocateUninitializedArray<byte>(ChunkBytes);
            return true;
        }

        public int CountEntries() => Active is null ? 0
            : Active.AsSpan(0, Used).Count((byte)'\n') + Waiting.Sum(w => w.Chunk.AsSpan(0, w.Length).Count((byte)'\n')) + Full.AsSpan(FullStart, FullLength - FullStart).Count((byte)'\n');

        public void Swap()
        {
            (Active, Full) = (Full, Active);
            FullLength = Used;
            Used = 0;
        }

        /// <summary>Puts the active chunk behind the others and starts a new one.</summary>
        public void Queue()
        {
            Waiting.Enqueue((Active!, Used));
            Active = GC.AllocateUninitializedArray<byte>(ChunkBytes);
            Used = 0;
        }

        /// <summary>Moves the oldest waiting chunk to <see cref="Full"/>, which must be free.</summary>
        public bool TakeWaiting()
        {
            if (!Waiting.TryDequeue(out (byte[] Chunk, int Length) next))
            {
                return false;
            }

            (Full, FullLength) = next;
            return true;
        }

        public void Release(MemoryBudget? budget)
        {
            Waiting.Clear();
            if (Active is not null)
            {
                budget?.Release(MemoryUse.Logging, 2 * ChunkBytes);
                Active = null;
                Full = null;
            }
        }
    }
}
