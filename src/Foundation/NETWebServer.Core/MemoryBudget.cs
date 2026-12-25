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
    Cache,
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
    private long _limit;
    private long _used;

    public MemoryBudget(long limitBytes)
    {
        Limit = limitBytes;
    }

    /// <summary>May change while in use. A lower limit takes back nothing; it only stops growth.</summary>
    public long Limit
    {
        get => Volatile.Read(ref _limit);
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1024 * 1024);
            Volatile.Write(ref _limit, value);
        }
    }

    public long Used => Volatile.Read(ref _used);

    public MemoryPressure Pressure
    {
        get
        {
            long used = Used;
            long hundredth = Limit / 100;
            return used >= hundredth * 95 ? MemoryPressure.Critical
                : used >= hundredth * 80 ? MemoryPressure.High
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
