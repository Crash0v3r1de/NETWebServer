using System.Runtime.CompilerServices;

namespace NETWebServer.Core;

public enum BufferSize
{
    /// <summary>4 KB: normal requests and small responses.</summary>
    Small,

    /// <summary>16 KB: long request headers and body data.</summary>
    Medium,

    /// <summary>32 KB: the largest request header the server accepts.</summary>
    Large,
}

/// <summary>
/// Hands out fixed-size blocks cut from pinned slabs. Pinned memory lets the sockets use the
/// blocks directly, and slabs keep them from fragmenting the garbage-collected heap.
/// </summary>
/// <remarks>
/// Every block is cleared when it is returned, so data from one client can never appear in
/// another client's buffer.
/// </remarks>
public sealed class BufferPool
{
    public const int SmallBytes = 4 * 1024;
    public const int MediumBytes = 16 * 1024;
    public const int LargeBytes = 32 * 1024;

    private readonly SizeClass[] _classes;

    public BufferPool(MemoryBudget budget)
    {
        ArgumentNullException.ThrowIfNull(budget);
        _classes =
        [
            new SizeClass(budget, SmallBytes, blocksPerSlab: 32),
            new SizeClass(budget, MediumBytes, blocksPerSlab: 16),
            new SizeClass(budget, LargeBytes, blocksPerSlab: 8),
        ];
    }

    /// <summary>Blocks currently rented, of all sizes. Tests use it to find leaks.</summary>
    public long Rented
    {
        get
        {
            long sum = 0;
            foreach (SizeClass c in _classes)
            {
                sum += c.Rented;
            }

            return sum;
        }
    }

    public static int BytesOf(BufferSize size) => size switch
    {
        BufferSize.Small => SmallBytes,
        BufferSize.Medium => MediumBytes,
        BufferSize.Large => LargeBytes,
        _ => throw new ArgumentOutOfRangeException(nameof(size)),
    };

    /// <summary>Rents a block. Returns false when the memory budget is used up.</summary>
    public bool TryRent(BufferSize size, out BufferLease lease) => _classes[(int)size].TryRent(out lease);

    /// <summary>Gives completely unused slabs back to the garbage collector.</summary>
    public void Trim()
    {
        foreach (SizeClass c in _classes)
        {
            c.Trim();
        }
    }

    internal sealed class Block(SizeClass owner, Slab slab, Memory<byte> memory)
    {
        public readonly SizeClass Owner = owner;
        public readonly Slab Slab = slab;
        public readonly Memory<byte> Memory = memory;

        /// <summary>Odd while rented, even while free. A lease is valid only for its own generation.</summary>
        public int Generation;
    }

    internal sealed class Slab
    {
        public int FreeSeen;
    }

    internal sealed class SizeClass
    {
        private readonly MemoryBudget _budget;
        private readonly int _blockBytes;
        private readonly int _blocksPerSlab;
        private readonly Stripe[] _stripes;
        private readonly Lock _growLock = new();
        private long _rented;

        public SizeClass(MemoryBudget budget, int blockBytes, int blocksPerSlab)
        {
            _budget = budget;
            _blockBytes = blockBytes;
            _blocksPerSlab = blocksPerSlab;
            _stripes = new Stripe[Math.Clamp(Environment.ProcessorCount, 1, 16)];
            for (int i = 0; i < _stripes.Length; i++)
            {
                _stripes[i] = new Stripe();
            }
        }

        public long Rented => Volatile.Read(ref _rented);

        public bool TryRent(out BufferLease lease)
        {
            Block? block = TakeFree();
            if (block is null && !TryGrow(out block))
            {
                lease = default;
                return false;
            }

            Interlocked.Increment(ref _rented);
            lease = new BufferLease(block!, Interlocked.Increment(ref block!.Generation));
            return true;
        }

        public void Return(Block block, int generation)
        {
            // Only one caller can move the generation on, so a second return is always caught.
            if (Interlocked.CompareExchange(ref block.Generation, generation + 1, generation) != generation)
            {
                ThrowStale();
            }

            block.Memory.Span.Clear();
            Interlocked.Decrement(ref _rented);
            Stripe stripe = _stripes[Thread.GetCurrentProcessorId() % _stripes.Length];
            lock (stripe)
            {
                stripe.Push(block);
            }
        }

        public void Trim()
        {
            lock (_growLock)
            {
                var free = new List<Block>();
                foreach (Stripe stripe in _stripes)
                {
                    lock (stripe)
                    {
                        while (stripe.TryPop(out Block? block))
                        {
                            free.Add(block);
                        }

                        stripe.Shrink();
                    }
                }

                foreach (Block block in free)
                {
                    block.Slab.FreeSeen = 0;
                }

                foreach (Block block in free)
                {
                    block.Slab.FreeSeen++;
                }

                // Keep one empty slab, so that light traffic does not allocate and trim in turns.
                Slab? keep = null;
                int dropped = 0;
                int next = 0;
                foreach (Block block in free)
                {
                    if (block.Slab.FreeSeen == _blocksPerSlab)
                    {
                        keep ??= block.Slab;
                        if (keep != block.Slab)
                        {
                            dropped++;
                            continue;
                        }
                    }

                    Stripe stripe = _stripes[next++ % _stripes.Length];
                    lock (stripe)
                    {
                        stripe.Push(block);
                    }
                }

                _budget.Release(MemoryUse.Buffers, (long)dropped * _blockBytes);
            }
        }

        internal static void ThrowStale() =>
            throw new InvalidOperationException("The buffer was already returned.");

        private Block? TakeFree()
        {
            int start = Thread.GetCurrentProcessorId() % _stripes.Length;
            for (int i = 0; i < _stripes.Length; i++)
            {
                Stripe stripe = _stripes[(start + i) % _stripes.Length];
                if (stripe.LooksEmpty)
                {
                    continue;
                }

                lock (stripe)
                {
                    if (stripe.TryPop(out Block? block))
                    {
                        return block;
                    }
                }
            }

            return null;
        }

        private bool TryGrow(out Block? first)
        {
            lock (_growLock)
            {
                // Another thread may have grown the pool while this one waited.
                first = TakeFree();
                if (first is not null)
                {
                    return true;
                }

                int slabBytes = _blockBytes * _blocksPerSlab;
                if (!_budget.TryCharge(MemoryUse.Buffers, slabBytes))
                {
                    return false;
                }

                byte[] memory = GC.AllocateArray<byte>(slabBytes, pinned: true);
                var slab = new Slab();
                first = new Block(this, slab, memory.AsMemory(0, _blockBytes));
                for (int i = 1; i < _blocksPerSlab; i++)
                {
                    var block = new Block(this, slab, memory.AsMemory(i * _blockBytes, _blockBytes));
                    Stripe stripe = _stripes[i % _stripes.Length];
                    lock (stripe)
                    {
                        stripe.Push(block);
                    }
                }

                return true;
            }
        }
    }

    internal sealed class Stripe
    {
        private Block?[] _items = new Block?[8];
        private int _count;

        public bool LooksEmpty => Volatile.Read(ref _count) == 0;

        public void Push(Block block)
        {
            if (_count == _items.Length)
            {
                Array.Resize(ref _items, _items.Length * 2);
            }

            _items[_count] = block;
            _count++;
        }

        public bool TryPop([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Block? block)
        {
            if (_count == 0)
            {
                block = null;
                return false;
            }

            _count--;
            block = _items[_count]!;
            _items[_count] = null;
            return true;
        }

        public void Shrink()
        {
            if (_count == 0 && _items.Length > 64)
            {
                _items = new Block?[8];
            }
        }
    }
}

/// <summary>
/// The right to use one pooled block. Using or returning it after it was returned throws, in
/// release builds too: the check is one comparison, and the fault it catches would leak data
/// between clients.
/// </summary>
public readonly struct BufferLease : IEquatable<BufferLease>
{
    private readonly BufferPool.Block? _block;
    private readonly int _generation;

    internal BufferLease(BufferPool.Block block, int generation)
    {
        _block = block;
        _generation = generation;
    }

    public bool IsEmpty => _block is null;

    public int Length => _block is null ? 0 : _block.Memory.Length;

    public Memory<byte> Memory
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            BufferPool.Block? block = _block;
            if (block is null || Volatile.Read(ref block.Generation) != _generation)
            {
                BufferPool.SizeClass.ThrowStale();
            }

            return block!.Memory;
        }
    }

    public Span<byte> Span => Memory.Span;

    /// <summary>Clears the block and gives it back. An empty lease does nothing.</summary>
    public void Return() => _block?.Owner.Return(_block, _generation);

    public bool Equals(BufferLease other) => _block == other._block && _generation == other._generation;

    public override bool Equals(object? obj) => obj is BufferLease other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(_block, _generation);

    public static bool operator ==(BufferLease left, BufferLease right) => left.Equals(right);

    public static bool operator !=(BufferLease left, BufferLease right) => !left.Equals(right);
}
