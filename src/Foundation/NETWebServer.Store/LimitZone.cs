using System.Buffers;
using System.Numerics;
using System.Security.Cryptography;

namespace NETWebServer.Store;

/// <summary>What a zone counts.</summary>
public enum ZoneKind
{
    /// <summary>Requests per time, as a leaky bucket.</summary>
    Rate,

    /// <summary>Requests that are open at the same time.</summary>
    Concurrency,

    /// <summary>Requests in a period such as a day.</summary>
    Quota,
}

/// <summary>A table of counters with a fixed size.</summary>
public sealed class LimitZone
{
    /// <summary>The smallest zone, as in nginx.</summary>
    public const long MinBytes = 32 * 1024;

    /// <summary>One request in the unit of <see cref="TryTake"/>, so that whole numbers are exact enough.</summary>
    public const long OneRequest = 1000;

    private const int EntryBytes = 56;
    private const int SaltBytes = 16;

    private readonly byte[] _salt = RandomNumberGenerator.GetBytes(SaltBytes);
    private readonly Shard[] _shards;

    public LimitZone(ZoneKind kind, long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bytes, MinBytes);
        Kind = kind;
        Bytes = bytes;
        int capacity = (int)Math.Min(bytes / EntryBytes, 1 << 28);

        // Keys are spread by chance. Small parts would fill up while others still have room.
        int shards = 1 << Math.Clamp(BitOperations.Log2(((uint)capacity / 2048) | 1), 0, 4);
        _shards = [.. Enumerable.Range(0, shards).Select(_ => new Shard(capacity / shards))];
    }

    public ZoneKind Kind { get; }

    public long Bytes { get; }

    /// <summary>How many keys the zone holds now.</summary>
    public int Count => _shards.Sum(s => Volatile.Read(ref s.Count));

    /// <summary>How many keys fit.</summary>
    public int Capacity => _shards.Sum(s => s.Capacity);

    /// <summary>How often a key was forgotten or refused because the zone was full.</summary>
    public long Overflows => _shards.Sum(s => Volatile.Read(ref s.Overflows));

    /// <summary>Turns a value into a key.</summary>
    public UInt128 KeyFor(ReadOnlySpan<byte> value)
    {
        int length = SaltBytes + value.Length;
        byte[]? rented = length > 256 ? ArrayPool<byte>.Shared.Rent(length) : null;
        Span<byte> input = rented ?? stackalloc byte[256];
        _salt.CopyTo(input);
        value.CopyTo(input[SaltBytes..]);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(input[..length], hash);
        if (rented is not null)
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        return BitConverter.ToUInt128(hash);
    }

    /// <summary>Asks for one request from a leaky bucket.</summary>
    /// <param name="key">From <see cref="KeyFor"/>.</param>
    /// <param name="now">Milliseconds of a clock that never goes back.</param>
    /// <param name="rate">Allowed requests per 1,000 seconds.</param>
    /// <param name="burst">How far the bucket may fill, in units of <see cref="OneRequest"/>.</param>
    /// <param name="commit">Whether to count the request, or only to look.</param>
    /// <param name="excess">How full the bucket would be.</param>
    /// <returns>False if the request is too much. It is not counted then.</returns>
    public bool TryTake(UInt128 key, long now, long rate, long burst, bool commit, out long excess)
    {
        Shard shard = ShardOf(key);
        lock (shard)
        {
            int index = shard.Find(key);
            if (index < 0)
            {
                excess = 0;
                if (commit)
                {
                    shard.Add(key, evict: true, out index);
                    shard.Entries[index].Time = now;
                }

                return true;
            }

            ref Entry entry = ref shard.Entries[index];
            long passed = Math.Max(now - entry.Time, 0);

            // A high rate and a long pause together are too large for a long.
            Int128 drained = (Int128)passed * rate / 1000;
            excess = drained >= entry.Value + OneRequest ? 0 : entry.Value - (long)drained + OneRequest;
            if (excess > burst)
            {
                shard.Touch(index);
                return false;
            }

            if (commit)
            {
                entry.Value = excess;
                entry.Time = now;
                shard.Touch(index);
            }

            return true;
        }
    }

    /// <summary>Counts one more open request. Every success needs one <see cref="Leave"/>.</summary>
    public bool TryEnter(UInt128 key, long max)
    {
        Shard shard = ShardOf(key);
        lock (shard)
        {
            int index = shard.Find(key);
            if (index < 0 && !shard.Add(key, evict: false, out index))
            {
                return false;
            }

            ref Entry entry = ref shard.Entries[index];
            if (entry.Value >= max)
            {
                return false;
            }

            entry.Value++;
            return true;
        }
    }

    public void Leave(UInt128 key)
    {
        Shard shard = ShardOf(key);
        lock (shard)
        {
            int index = shard.Find(key);
            if (index >= 0 && --shard.Entries[index].Value == 0)
            {
                shard.Remove(index);
            }
        }
    }

    /// <summary>Counts one more request in a period.</summary>
    /// <param name="key">From <see cref="KeyFor"/>.</param>
    /// <param name="period">The number of the period. Another number starts at zero again.</param>
    /// <param name="max">The most requests in one period.</param>
    /// <param name="used">How many there are now.</param>
    /// <returns>False if the request is too much. It is not counted then.</returns>
    public bool TryCount(UInt128 key, long period, long max, out long used)
    {
        Shard shard = ShardOf(key);
        lock (shard)
        {
            int index = shard.Find(key);
            if (index < 0)
            {
                shard.Add(key, evict: true, out index);
            }

            ref Entry entry = ref shard.Entries[index];
            if (entry.Time != period)
            {
                entry.Time = period;
                entry.Value = 0;
            }

            shard.Touch(index);
            used = entry.Value;
            if (used >= max)
            {
                return false;
            }

            used = ++entry.Value;
            return true;
        }
    }

    /// <summary>Takes back one <see cref="TryCount"/>, because the request was refused for another reason.</summary>
    public void Uncount(UInt128 key, long period)
    {
        Shard shard = ShardOf(key);
        lock (shard)
        {
            int index = shard.Find(key);
            if (index >= 0 && shard.Entries[index].Time == period && shard.Entries[index].Value > 0)
            {
                shard.Entries[index].Value--;
            }
        }
    }

    private Shard ShardOf(UInt128 key) => _shards[(int)(key >> 120) & (_shards.Length - 1)];

    private struct Entry
    {
        public UInt128 Key;
        public long Time;
        public long Value;
        public int Next;
        public int Newer;
        public int Older;
    }

    /// <summary>A part of the zone with its own lock. Links are positions in the array, and -1 means none.</summary>
    private sealed class Shard
    {
        public readonly Entry[] Entries;
        public int Count;
        public long Overflows;

        private readonly int[] _buckets;
        private int _firstFree;
        private int _newest = -1;
        private int _oldest = -1;

        public Shard(int capacity)
        {
            Entries = new Entry[capacity];
            _buckets = new int[BitOperations.RoundUpToPowerOf2((uint)capacity) / 2];
            Array.Fill(_buckets, -1);
            for (int i = 0; i < capacity; i++)
            {
                Entries[i].Next = i + 1 < capacity ? i + 1 : -1;
            }
        }

        public int Capacity => Entries.Length;

        public int Find(UInt128 key)
        {
            int index = Bucket(key);
            while (index >= 0 && Entries[index].Key != key)
            {
                index = Entries[index].Next;
            }

            return index;
        }

        /// <summary>Adds a key that is not there yet.</summary>
        public bool Add(UInt128 key, bool evict, out int index)
        {
            if (_firstFree < 0)
            {
                Overflows++;
                if (!evict)
                {
                    index = -1;
                    return false;
                }

                Remove(_oldest);
            }

            index = _firstFree;
            ref Entry entry = ref Entries[index];
            _firstFree = entry.Next;
            ref int bucket = ref Bucket(key);
            entry = new Entry { Key = key, Next = bucket };
            bucket = index;
            LinkNewest(index);
            Count++;
            return true;
        }

        public void Remove(int index)
        {
            ref int link = ref Bucket(Entries[index].Key);
            while (link != index)
            {
                link = ref Entries[link].Next;
            }

            link = Entries[index].Next;
            Unlink(index);
            Entries[index].Next = _firstFree;
            _firstFree = index;
            Count--;
        }

        public void Touch(int index)
        {
            if (_newest != index)
            {
                Unlink(index);
                LinkNewest(index);
            }
        }

        private ref int Bucket(UInt128 key) => ref _buckets[(int)((ulong)key & (ulong)(_buckets.Length - 1))];

        private void LinkNewest(int index)
        {
            Entries[index].Older = _newest;
            Entries[index].Newer = -1;
            if (_newest >= 0)
            {
                Entries[_newest].Newer = index;
            }
            else
            {
                _oldest = index;
            }

            _newest = index;
        }

        private void Unlink(int index)
        {
            (int newer, int older) = (Entries[index].Newer, Entries[index].Older);
            if (newer >= 0)
            {
                Entries[newer].Older = older;
            }
            else
            {
                _newest = older;
            }

            if (older >= 0)
            {
                Entries[older].Newer = newer;
            }
            else
            {
                _oldest = newer;
            }
        }
    }
}
