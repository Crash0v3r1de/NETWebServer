using NETWebServer.Core;

namespace NETWebServer.Store.Tests;

public class LimitZoneTests
{
    private const long TenPerSecond = 10_000;

    [Fact]
    public void A_bucket_fills_and_drains()
    {
        var zone = new LimitZone(ZoneKind.Rate, LimitZone.MinBytes);
        UInt128 key = zone.KeyFor("client"u8);
        Assert.True(zone.TryTake(key, 0, TenPerSecond, 2000, true, out long excess));
        Assert.Equal(0, excess);
        Assert.True(zone.TryTake(key, 0, TenPerSecond, 2000, true, out excess));
        Assert.Equal(1000, excess);
        Assert.True(zone.TryTake(key, 0, TenPerSecond, 2000, true, out _));
        Assert.False(zone.TryTake(key, 0, TenPerSecond, 2000, true, out excess));
        Assert.Equal(3000, excess);

        // 100 ms is one request.
        Assert.False(zone.TryTake(key, 99, TenPerSecond, 2000, true, out _));
        Assert.True(zone.TryTake(key, 100, TenPerSecond, 2000, true, out _));
        Assert.False(zone.TryTake(key, 100, TenPerSecond, 2000, true, out _));
        Assert.True(zone.TryTake(key, long.MaxValue / 2, 1_000_000_000_000, 0, true, out excess));
        Assert.Equal(0, excess);
    }

    [Fact]
    public void Looking_does_not_count()
    {
        var zone = new LimitZone(ZoneKind.Rate, LimitZone.MinBytes);
        UInt128 key = zone.KeyFor("client"u8);
        for (int i = 0; i < 10; i++)
        {
            Assert.True(zone.TryTake(key, 0, TenPerSecond, 0, false, out _));
        }

        Assert.Equal(0, zone.Count);
    }

    [Fact]
    public void A_full_zone_forgets_the_client_that_was_idle_longest()
    {
        var zone = new LimitZone(ZoneKind.Rate, LimitZone.MinBytes);
        UInt128 busy = zone.KeyFor("busy"u8);
        zone.TryTake(busy, 0, 1, 0, true, out _);
        for (int i = 0; i < zone.Capacity * 3; i++)
        {
            Assert.True(zone.TryTake(zone.KeyFor(BitConverter.GetBytes(i)), 0, 1, 0, true, out _));
            Assert.False(zone.TryTake(busy, 0, 1, 0, true, out _));
        }

        Assert.Equal(zone.Capacity, zone.Count);
        Assert.True(zone.Overflows > 0);
    }

    [Fact]
    public void Open_requests_are_never_forgotten()
    {
        var zone = new LimitZone(ZoneKind.Concurrency, LimitZone.MinBytes);
        UInt128[] keys = [.. Enumerable.Range(0, zone.Capacity).Select(i => zone.KeyFor(BitConverter.GetBytes(i)))];
        Assert.All(keys, k => Assert.True(zone.TryEnter(k, 2)));
        Assert.False(zone.TryEnter(zone.KeyFor("new"u8), 2));
        Assert.All(keys, k => Assert.True(zone.TryEnter(k, 2)));
        Assert.All(keys, k => Assert.False(zone.TryEnter(k, 2)));
        Assert.All(keys, k => zone.Leave(k));
        Assert.All(keys, k => zone.Leave(k));
        Assert.Equal(0, zone.Count);
        Assert.True(zone.TryEnter(zone.KeyFor("new"u8), 2));
    }

    [Fact]
    public async Task Many_threads_never_pass_the_limit()
    {
        var zone = new LimitZone(ZoneKind.Concurrency, 1 << 20);
        int open = 0;
        int most = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(() =>
        {
            var random = new Random(t);
            for (int i = 0; i < 50_000; i++)
            {
                UInt128 own = zone.KeyFor([(byte)random.Next(200), (byte)random.Next(50)]);
                bool ownOk = zone.TryEnter(own, 3);
                if (zone.TryEnter(UInt128.One, 3))
                {
                    int now = Interlocked.Increment(ref open);
                    if (now > Volatile.Read(ref most))
                    {
                        Volatile.Write(ref most, now);
                    }

                    Interlocked.Decrement(ref open);
                    zone.Leave(UInt128.One);
                }

                if (ownOk)
                {
                    zone.Leave(own);
                }
            }
        }, TestContext.Current.CancellationToken)));
        Assert.InRange(most, 1, 3);
        Assert.Equal(0, zone.Count);
    }

    [Fact]
    public void Counts_requests_in_a_period()
    {
        var zone = new LimitZone(ZoneKind.Quota, LimitZone.MinBytes);
        UInt128 key = zone.KeyFor("a"u8);
        for (int i = 1; i <= 3; i++)
        {
            Assert.True(zone.TryCount(key, 7, 3, out long used));
            Assert.Equal(i, used);
        }

        Assert.False(zone.TryCount(key, 7, 3, out long full));
        Assert.Equal(3, full);
        Assert.True(zone.TryCount(zone.KeyFor("b"u8), 7, 3, out _));

        // One is given back, but not to a period that has ended.
        zone.Uncount(key, 6);
        Assert.False(zone.TryCount(key, 7, 3, out _));
        zone.Uncount(key, 7);
        Assert.True(zone.TryCount(key, 7, 3, out _));

        Assert.True(zone.TryCount(key, 8, 3, out long next));
        Assert.Equal(1, next);
        zone.Uncount(key, 8);
        zone.Uncount(key, 8);
        zone.Uncount(zone.KeyFor("unknown"u8), 8);
        Assert.True(zone.TryCount(key, 8, 1, out next));
        Assert.Equal(1, next);
        Assert.False(zone.TryCount(zone.KeyFor("c"u8), 8, 0, out _));
    }

    [Fact]
    public void A_full_quota_zone_forgets_the_key_that_was_used_longest_ago()
    {
        var zone = new LimitZone(ZoneKind.Quota, LimitZone.MinBytes);
        UInt128 busy = zone.KeyFor("busy"u8);
        for (int i = 0; i < zone.Capacity * 3; i++)
        {
            Assert.Equal(i < 2, zone.TryCount(busy, 1, 2, out _));
            zone.TryCount(zone.KeyFor(BitConverter.GetBytes(i)), 1, 2, out _);
        }

        Assert.Equal(zone.Capacity, zone.Count);
        Assert.True(zone.Overflows > 0);
    }

    [Fact]
    public void Two_zones_have_different_keys_for_one_value() =>
        Assert.NotEqual(new LimitZone(ZoneKind.Rate, LimitZone.MinBytes).KeyFor("a"u8), new LimitZone(ZoneKind.Rate, LimitZone.MinBytes).KeyFor("a"u8));

    [Fact]
    public void Zones_live_while_a_configuration_uses_them()
    {
        var budget = new MemoryBudget(1 << 20);
        var zones = new ZoneRegistry(budget);
        var id = new ZoneId(ZoneKind.Rate, "a", 1 << 19, "$x");
        LimitZone first = zones.Acquire(id)!;
        Assert.Same(first, zones.Acquire(id));
        Assert.Null(zones.Acquire(id with { Key = "$y", Bytes = 1 << 20 }));
        zones.Release(id);
        Assert.Same(first, zones.Acquire(id));
        zones.Release(id);
        zones.Release(id);
        Assert.Empty(zones.All);
        Assert.Equal(0, budget.Used);
    }
}
