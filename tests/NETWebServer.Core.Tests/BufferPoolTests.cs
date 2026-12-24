namespace NETWebServer.Core.Tests;

public class BufferPoolTests
{
    private readonly MemoryBudget _budget = new(64 << 20);

    [Fact]
    public void Returned_buffers_are_cleared()
    {
        var pool = new BufferPool(_budget);
        for (int i = 0; i < 200; i++)
        {
            Assert.True(pool.TryRent(BufferSize.Small, out BufferLease lease));
            Assert.False(lease.Span.ContainsAnyExcept((byte)0));
            lease.Span.Fill(0xAA);
            lease.Return();
        }

        Assert.Equal(0, pool.Rented);
    }

    [Fact]
    public void Double_return_and_use_after_return_throw()
    {
        var pool = new BufferPool(_budget);
        pool.TryRent(BufferSize.Medium, out BufferLease lease);
        lease.Return();
        Assert.Throws<InvalidOperationException>(lease.Return);
        Assert.Throws<InvalidOperationException>(() => lease.Memory);
    }

    [Fact]
    public void A_stale_lease_cannot_touch_the_next_owner()
    {
        var pool = new BufferPool(_budget);
        var stale = new List<BufferLease>();
        for (int i = 0; i < 64; i++)
        {
            pool.TryRent(BufferSize.Large, out BufferLease lease);
            stale.Add(lease);
        }

        stale.ForEach(l => l.Return());
        for (int i = 0; i < 64; i++)
        {
            pool.TryRent(BufferSize.Large, out _);
        }

        Assert.All(stale, l => Assert.Throws<InvalidOperationException>(() => l.Span.Clear()));
        Assert.All(stale, l => Assert.Throws<InvalidOperationException>(l.Return));
    }

    [Fact]
    public void Empty_lease_is_harmless()
    {
        default(BufferLease).Return();
        Assert.Equal(0, default(BufferLease).Length);
    }

    [Fact]
    public void Budget_stops_growth_and_trim_gives_memory_back()
    {
        var budget = new MemoryBudget(1 << 20);
        var pool = new BufferPool(budget);
        var leases = new List<BufferLease>();
        while (pool.TryRent(BufferSize.Small, out BufferLease lease))
        {
            leases.Add(lease);
        }

        Assert.Equal(256, leases.Count);
        Assert.Equal(1 << 20, budget.UsedBy(MemoryUse.Buffers));
        leases.ForEach(l => l.Return());
        pool.Trim();
        Assert.Equal(32 * BufferPool.SmallBytes, budget.Used);
        Assert.True(pool.TryRent(BufferSize.Small, out _));
    }

    [Fact]
    public void Trim_keeps_slabs_that_are_in_use()
    {
        var pool = new BufferPool(_budget);
        var leases = new List<BufferLease>();
        for (int i = 0; i < 320; i++)
        {
            pool.TryRent(BufferSize.Small, out BufferLease lease);
            lease.Span.Fill((byte)i);
            leases.Add(lease);
        }

        for (int i = 1; i < leases.Count; i++)
        {
            leases[i].Return();
        }

        pool.Trim();
        Assert.Equal(1, pool.Rented);
        Assert.False(leases[0].Span.ContainsAnyExcept((byte)0));
        leases[0].Return();
        pool.Trim();
        Assert.Equal(32 * BufferPool.SmallBytes, _budget.Used);
    }

    [Fact]
    public async Task Many_threads_never_share_a_buffer()
    {
        var pool = new BufferPool(_budget);
        await Task.WhenAll(Enumerable.Range(1, 16).Select(id => Task.Run(() =>
        {
            var random = new Random(id);
            for (int i = 0; i < 20_000; i++)
            {
                Assert.True(pool.TryRent((BufferSize)random.Next(3), out BufferLease lease));
                lease.Span[..64].Fill((byte)id);
                Thread.SpinWait(random.Next(20));
                Assert.False(lease.Span[..64].ContainsAnyExcept((byte)id));
                lease.Return();
                if (i % 5000 == 0)
                {
                    pool.Trim();
                }
            }
        })));
        Assert.Equal(0, pool.Rented);
    }

    [Fact]
    public void Renting_does_not_allocate()
    {
        var pool = new BufferPool(_budget);
        pool.TryRent(BufferSize.Small, out BufferLease first);
        first.Return();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            pool.TryRent(BufferSize.Small, out BufferLease lease);
            lease.Return();
        }

        // Moving between processors may let one stripe's list grow; nothing may grow per rent.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 4096);
    }
}

public class MemoryBudgetTests
{
    [Fact]
    public void Pressure_follows_use()
    {
        var budget = new MemoryBudget(100 << 20);
        Assert.Equal(MemoryPressure.Normal, budget.Pressure);
        Assert.True(budget.TryCharge(MemoryUse.Store, 81 << 20));
        Assert.Equal(MemoryPressure.High, budget.Pressure);
        Assert.True(budget.TryCharge(MemoryUse.Buffers, 15 << 20));
        Assert.Equal(MemoryPressure.Critical, budget.Pressure);
        Assert.False(budget.TryCharge(MemoryUse.Buffers, 5 << 20));
        Assert.Equal(96 << 20, budget.Used);
        budget.Release(MemoryUse.Store, 81 << 20);
        Assert.Equal(MemoryPressure.Normal, budget.Pressure);
        Assert.Equal(15 << 20, budget.UsedBy(MemoryUse.Buffers));
    }
}

public class ByteWriterTests
{
    [Fact]
    public void Truncates_instead_of_overrunning()
    {
        Span<byte> buffer = stackalloc byte[8];
        var writer = new ByteWriter(buffer);
        writer.Append("12345"u8);
        writer.Append("67890"u8);
        Assert.True(writer.Truncated);
        Assert.Equal("12345678"u8, writer.Written);
        writer.Append(5);
        writer.Append((byte)'x');
        Assert.Equal(8, writer.Length);
    }

    [Theory]
    [InlineData(0, "0.000")]
    [InlineData(1042, "1.042")]
    [InlineData(-5, "0.000")]
    public void Formats_seconds(long ms, string expected)
    {
        Span<byte> buffer = stackalloc byte[32];
        var writer = new ByteWriter(buffer);
        writer.AppendSeconds(ms);
        Assert.Equal(expected, System.Text.Encoding.ASCII.GetString(writer.Written));
    }
}
