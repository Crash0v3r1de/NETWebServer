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
        _thread = new Thread(Run) { IsBackground = true, Name = "nws-log" };
        _thread.Start();
    }

    /// <summary>Called on the log thread when an output fails. It must not write to the failing log.</summary>
    public Action<LogChannel, Exception>? OnWriteFailed { get; set; }

    /// <summary>Creates a log. The pump owns the output and closes it.</summary>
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

        foreach (LogChannel channel in _channels)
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
        while (!_stopping)
        {
            _hasData.WaitOne();
            _urgent.Wait(BatchDelayMs);
            _urgent.Reset();
            foreach (LogChannel channel in _channels)
            {
                channel.Drain();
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

    private readonly LogPump _pump;
    private readonly LogOutput _output;
    private readonly LogOverflow _overflow;
    private readonly bool _immediate;
    private readonly MemoryBudget? _budget;
    private readonly Stripe[] _stripes;
    private readonly Lock _outputLock = new();
    private long _dropped;
    private long _failedWrites;
    private volatile bool _reopen;
    private volatile bool _closed;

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
    }

    public string Name => _output.Name;

    /// <summary>Entries left out because the buffers were full or the log was closed.</summary>
    public long Dropped => Volatile.Read(ref _dropped);

    /// <summary>Batches the output refused, for example because the disk was full.</summary>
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
        try
        {
            while (true)
            {
                if (_closed || !stripe.Prepare(_budget))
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

    internal void RequestReopen() => _reopen = true;

    internal void Drain()
    {
        lock (_outputLock)
        {
            if (_reopen)
            {
                _reopen = false;
                Try(_output.Reopen);
            }

            foreach (Stripe stripe in _stripes)
            {
                DrainStripe(stripe);
            }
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
            Drain();
            foreach (Stripe stripe in _stripes)
            {
                lock (stripe)
                {
                    stripe.Release(_budget);
                }
            }

            Try(_output.Dispose);
        }
    }

    private void DrainStripe(Stripe stripe)
    {
        while (true)
        {
            byte[] chunk;
            int length;
            lock (stripe)
            {
                if (stripe.FullLength == 0)
                {
                    if (stripe.Used == 0)
                    {
                        return;
                    }

                    stripe.Swap();
                }

                chunk = stripe.Full!;
                length = stripe.FullLength;
            }

            // Written outside the stripe's lock: requests keep filling the other chunk meanwhile.
            try
            {
                _output.Write(chunk.AsSpan(0, length));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                Interlocked.Increment(ref _failedWrites);
                _pump.Failed(this, e);
            }

            lock (stripe)
            {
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

        public void Swap()
        {
            (Active, Full) = (Full, Active);
            FullLength = Used;
            Used = 0;
        }

        public void Release(MemoryBudget? budget)
        {
            if (Active is not null)
            {
                budget?.Release(MemoryUse.Logging, 2 * ChunkBytes);
                Active = null;
                Full = null;
            }
        }
    }
}
