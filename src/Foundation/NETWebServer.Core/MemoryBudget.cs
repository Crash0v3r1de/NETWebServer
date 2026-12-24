namespace NETWebServer.Core;

/// <summary>What a charged block of memory is used for.</summary>
public enum MemoryUse
{
    Buffers,
    Connections,
    Logging,
    Store,
    Compression,
    Tls,
}

/// <summary>How close the process is to its memory budget.</summary>
public enum MemoryPressure
{
    Normal,

    /// <summary>80% used: close idle connections and stop growing caches.</summary>
    High,

    /// <summary>95% used: refuse new connections.</summary>
    Critical,
}

/// <summary>
/// One counter for all memory that grows with traffic, so that the server degrades
/// before the operating system stops it.
/// </summary>
public sealed class MemoryBudget
{
    private readonly long[] _byUse = new long[Enum.GetValues<MemoryUse>().Length];
    private readonly long _high;
    private readonly long _critical;
    private long _used;

    public MemoryBudget(long limitBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limitBytes, 1024 * 1024);
        Limit = limitBytes;
        _high = limitBytes / 100 * 80;
        _critical = limitBytes / 100 * 95;
    }

    public long Limit { get; }

    public long Used => Volatile.Read(ref _used);

    public MemoryPressure Pressure
    {
        get
        {
            long used = Used;
            return used >= _critical ? MemoryPressure.Critical
                : used >= _high ? MemoryPressure.High
                : MemoryPressure.Normal;
        }
    }

    public long UsedBy(MemoryUse use) => Volatile.Read(ref _byUse[(int)use]);

    /// <summary>Charges the amount, or changes nothing and returns false if it does not fit.</summary>
    public bool TryCharge(MemoryUse use, long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        long total = Interlocked.Add(ref _used, bytes);
        if (total > Limit)
        {
            Interlocked.Add(ref _used, -bytes);
            return false;
        }

        Interlocked.Add(ref _byUse[(int)use], bytes);
        return true;
    }

    public void Release(MemoryUse use, long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        Interlocked.Add(ref _byUse[(int)use], -bytes);
        Interlocked.Add(ref _used, -bytes);
    }
}
