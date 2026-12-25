using NETWebServer.Core;
using NETWebServer.Platform;

namespace NETWebServer.Net;

/// <summary>Why a new connection was not accepted.</summary>
public enum Refusal
{
    None,
    TotalLimit,
    ClientLimit,
    Memory,
}

/// <summary>Knows every open connection and decides whether another may be added.</summary>
public sealed class ConnectionTable
{
    /// <summary>
    /// Charged to the memory budget for each connection. Measured idle cost is lower on every
    /// system; the rest covers a request in progress.
    /// </summary>
    public const int BytesPerConnection = 8 * 1024;

    private readonly MemoryBudget _budget;
    private volatile int _maxTotal;
    private volatile int _maxPerClient;
    private volatile Func<ClientAddress, bool>? _isExempt;
    private readonly Shard[] _shards = [.. Enumerable.Range(0, 16).Select(_ => new Shard())];
    private readonly TaskCompletionSource _empty = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _count;
    private readonly long[] _refused = new long[Enum.GetValues<Refusal>().Length];
    private long _nextId;
    private volatile bool _closing;

    /// <param name="budget">The global memory budget.</param>
    /// <param name="maxTotal">Most connections at once.</param>
    /// <param name="maxPerClient">Most connections from one client, or zero for no limit.</param>
    public ConnectionTable(MemoryBudget budget, int maxTotal, int maxPerClient)
    {
        _budget = budget;
        SetLimits(maxTotal, maxPerClient);
    }

    /// <summary>Changes the limits. Open connections stay, even if there are more than allowed now.</summary>
    /// <param name="maxTotal">Most connections at once.</param>
    /// <param name="maxPerClient">Most connections from one client, or zero for no limit.</param>
    /// <param name="isExempt">Tells which addresses are load balancers, which connect for many clients.</param>
    public void SetLimits(int maxTotal, int maxPerClient, Func<ClientAddress, bool>? isExempt = null)
    {
        _isExempt = isExempt;
        _maxTotal = maxTotal;
        _maxPerClient = maxPerClient == 0 ? int.MaxValue : maxPerClient;
    }

    public int Count => Volatile.Read(ref _count);

    /// <summary>Connections accepted since the start.</summary>
    public long Accepted => Interlocked.Read(ref _nextId);

    public long RefusedFor(Refusal reason) => Interlocked.Read(ref _refused[(int)reason]);

    /// <summary>Reserves a place for a client. Every success must be followed by <see cref="Start"/> or <see cref="Release"/>.</summary>
    public Refusal TryReserve(ClientAddress client)
    {
        Refusal refusal = Reserve(client);
        if (refusal != Refusal.None)
        {
            Interlocked.Increment(ref _refused[(int)refusal]);
        }

        return refusal;
    }

    /// <summary>Whether a client would be refused now. For protocols that ask before they know if the address is real.</summary>
    public Refusal Check(ClientAddress client) =>
        _budget.Pressure == MemoryPressure.Critical ? Refusal.Memory
        : Count >= _maxTotal ? Refusal.TotalLimit
        : ShardOf(client.LimitKey).IsFull(client.LimitKey, _maxPerClient) && _isExempt?.Invoke(client) != true ? Refusal.ClientLimit
        : Refusal.None;

    private Refusal Reserve(ClientAddress client)
    {
        if (_budget.Pressure == MemoryPressure.Critical || !_budget.TryCharge(MemoryUse.Connections, BytesPerConnection))
        {
            return Refusal.Memory;
        }

        Refusal refusal = Refusal.None;
        if (Interlocked.Increment(ref _count) > _maxTotal)
        {
            refusal = Refusal.TotalLimit;
        }
        else if (!ShardOf(client.LimitKey).TryAdd(client.LimitKey, _maxPerClient)
            && !(_isExempt?.Invoke(client) == true && ShardOf(client.LimitKey).TryAdd(client.LimitKey, int.MaxValue)))
        {
            refusal = Refusal.ClientLimit;
        }

        if (refusal != Refusal.None)
        {
            ReleaseTotal();
        }

        return refusal;
    }

    public void Release(ClientAddress client)
    {
        ShardOf(client.LimitKey).Subtract(client.LimitKey);

        ReleaseTotal();
    }

    /// <summary>Adds the connection and starts it on the thread pool.</summary>
    public void Start(Connection connection, ClientAddress client)
    {
        ArgumentNullException.ThrowIfNull(connection);
        connection.Id = Interlocked.Increment(ref _nextId);
        connection.LimitKey = client.LimitKey;
        connection.Shard = (int)(connection.Id % _shards.Length);
        connection.Ended = End;
        _shards[connection.Shard].Link(connection);
        if (_closing)
        {
            // Accepted while CloseAll was already going through the table.
            connection.CloseWhenIdle();
        }

        PromptWork.Queue(() => _ = RunAsync(connection));
    }

    /// <summary>Closes waiting connections, longest open first within each shard, to free memory.</summary>
    public int CloseIdle(int max)
    {
        int closed = 0;
        foreach (Shard shard in _shards)
        {
            foreach (Connection connection in shard.Snapshot())
            {
                if (closed == max)
                {
                    return closed;
                }

                closed += connection.CloseIfIdle() ? 1 : 0;
            }
        }

        return closed;
    }

    /// <summary>Tells every connection that the settings have changed.</summary>
    public void SettingsChanged() => ForEach(c => c.SettingsChanged());

    /// <summary>
    /// Every settings object that some connection depends on. Settings that were replaced before
    /// this call and are not in the result will never be used again.
    /// </summary>
    public HashSet<object> CollectSettingsInUse()
    {
        var used = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (Shard shard in _shards)
        {
            shard.CollectSettingsInUse(used);
        }

        return used;
    }

    /// <summary>Lets every connection finish its current request, then aborts those that take too long.</summary>
    public async Task CloseAllAsync(TimeSpan grace)
    {
        _closing = true;
        ForEach(c => c.CloseWhenIdle());
        if (Count == 0)
        {
            return;
        }

        if (await Task.WhenAny(_empty.Task, Task.Delay(grace)).ConfigureAwait(false) != _empty.Task && Count > 0)
        {
            ForEach(c => c.Abort());
            await Task.WhenAny(_empty.Task, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
        }
    }

    private static async Task RunAsync(Connection connection)
    {
        try
        {
            await connection.RunAsync().ConfigureAwait(false);
        }
        finally
        {
            connection.Ended!(connection);
        }
    }

    private void End(Connection connection)
    {
        _shards[connection.Shard].Unlink(connection);
        ShardOf(connection.LimitKey).Subtract(connection.LimitKey);
        ReleaseTotal();
    }

    private void ReleaseTotal()
    {
        _budget.Release(MemoryUse.Connections, BytesPerConnection);
        if (Interlocked.Decrement(ref _count) == 0 && _closing)
        {
            _empty.TrySetResult();
        }
    }

    private void ForEach(Action<Connection> action)
    {
        foreach (Shard shard in _shards)
        {
            foreach (Connection connection in shard.Snapshot())
            {
                action(connection);
            }
        }
    }

    // UInt128's hash code is seeded per process, so clients cannot aim for one shard or bucket.
    private Shard ShardOf(UInt128 key) => _shards[(uint)key.GetHashCode() % (uint)_shards.Length];

    /// <summary>Two independent things share the lock: a list of connections and counts per client.</summary>
    private sealed class Shard
    {
        private readonly Lock _lock = new();
        private readonly Dictionary<UInt128, int> _perClient = [];
        private Connection? _first;
        private Connection? _last;

        public bool TryAdd(UInt128 key, int max)
        {
            lock (_lock)
            {
                ref int count = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(_perClient, key, out _);
                if (count >= max)
                {
                    return false;
                }

                count++;
                return true;
            }
        }

        public bool IsFull(UInt128 key, int max)
        {
            lock (_lock)
            {
                return _perClient.GetValueOrDefault(key) >= max;
            }
        }

        public void Subtract(UInt128 key)
        {
            lock (_lock)
            {
                if (--System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(_perClient, key) == 0)
                {
                    _perClient.Remove(key);
                }
            }
        }

        public void Link(Connection connection)
        {
            lock (_lock)
            {
                connection.Previous = _last;
                if (_last is null)
                {
                    _first = connection;
                }
                else
                {
                    _last.Next = connection;
                }

                _last = connection;
            }
        }

        public void Unlink(Connection connection)
        {
            lock (_lock)
            {
                if (connection.Previous is null)
                {
                    _first = connection.Next;
                }
                else
                {
                    connection.Previous.Next = connection.Next;
                }

                if (connection.Next is null)
                {
                    _last = connection.Previous;
                }
                else
                {
                    connection.Next.Previous = connection.Previous;
                }

                connection.Previous = null;
                connection.Next = null;
            }
        }

        public void CollectSettingsInUse(HashSet<object> used)
        {
            lock (_lock)
            {
                for (Connection? c = _first; c is not null; c = c.Next)
                {
                    if (c.SettingsInUse is { } settings)
                    {
                        used.Add(settings);
                    }
                }
            }
        }

        public List<Connection> Snapshot()
        {
            lock (_lock)
            {
                var list = new List<Connection>();
                for (Connection? c = _first; c is not null; c = c.Next)
                {
                    list.Add(c);
                }

                return list;
            }
        }
    }
}
