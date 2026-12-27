using System.Text;
using NETWebServer.Cache;
using NETWebServer.Core;
using NETWebServer.Http.Server.Tests;
using NETWebServer.Logging;

namespace NETWebServer.Proxy.Tests;

/// <summary>The files and the list of a cache, without a server around them.</summary>
public sealed class CacheZoneTests : IDisposable
{
    private readonly string _folder = Path.Combine(Directory.CreateTempSubdirectory("nws-cache-").FullName, "zone");
    private readonly LogPump _logs = new();
    private readonly TextOutput _text = new();
    private readonly MemoryBudget _budget = new(256 << 20);
    private readonly ErrorLog _log;

    public CacheZoneTests() => _log = new ErrorLog(_logs.Open(_text, LogOverflow.Wait, immediate: true), LogLevel.Info);

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static Freshness Minute => new(Now, Now + 60, 0, 0, false, false);

    public void Dispose()
    {
        _logs.Dispose();
        Directory.Delete(Path.GetDirectoryName(_folder)!, true);
        Assert.Equal(0, _budget.Used);
    }

    private ZoneOptions Options => new("main", _folder) { Levels = "1:2", IndexBytes = 1 << 20, MemoryBytes = 1 << 20 };

    private CacheZone Open(ZoneOptions? options = null)
    {
        CacheZone zone = CacheZone.Open(options ?? Options, _budget, _log);
        zone.Use(options ?? Options);
        return zone;
    }

    private async Task<bool> StoreAsync(CacheZone zone, string key, byte[] body, string tags = "", Freshness? freshness = null, Flight? flight = null)
    {
        byte[] text = Encoding.ASCII.GetBytes(key);
        var response = new StoredResponse { Status = 200, Key = text, ContentType = "text/plain"u8.ToArray(), Headers = "X-A: 1\r\n"u8.ToArray(), Tags = Encoding.ASCII.GetBytes(tags) };
        using CacheFill fill = zone.TryFill(CacheKey.Of(text), response, freshness ?? Minute, body.Length)!;
        for (int i = 0; i < body.Length; i += 10_000)
        {
            Assert.True(await fill.TryAddAsync(body.AsMemory(i, Math.Min(10_000, body.Length - i))), _text.ToString());
        }

        return await zone.CommitAsync(fill, flight);
    }

    private static async Task<byte[]?> LoadAsync(CacheZone zone, string key)
    {
        byte[] text = Encoding.ASCII.GetBytes(key);
        using CachedResponse? found = await zone.OpenAsync(CacheKey.Of(text), text);
        return found is null ? null : await ReadAsync(found);
    }

    private static async Task<byte[]> ReadAsync(CachedResponse found)
    {
        if (found.IsInMemory)
        {
            return found.Body.ToArray();
        }

        byte[] body = new byte[found.Response.BodyLength];
        int count;
        for (int position = 0; position < body.Length; position += count)
        {
            count = await found.ReadAsync(position, body.AsMemory(position));
            Assert.True(count > 0);
        }

        return body;
    }

    private static byte[] Bytes(int length, int seed = 1)
    {
        byte[] bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private string[] Files(string pattern = "*.*") =>
        [.. Directory.GetFiles(_folder, pattern, SearchOption.AllDirectories).Where(f => !f.EndsWith("cache.lock", StringComparison.Ordinal))];

    private static Task LoadedAsync(CacheZone zone) => TestServer.Eventually(() => zone.IsLoaded, "not loaded");

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    [InlineData(300_000)]
    public async Task Survives_a_restart(int length)
    {
        byte[] body = Bytes(length);
        using (CacheZone zone = Open())
        {
            Assert.True(await StoreAsync(zone, "a", body));
            Assert.Equal(body, await LoadAsync(zone, "a"));
        }

        using CacheZone again = Open();
        await LoadedAsync(again);
        Assert.Equal(1, again.Count);
        Assert.Equal(new FileInfo(Files()[0]).Length, again.Bytes);
        Assert.Equal(body, await LoadAsync(again, "a"));
        byte[] key = "a"u8.ToArray();
        using CachedResponse found = (await again.OpenAsync(CacheKey.Of(key), key))!;
        Assert.True(found.Freshness.IsFresh(Now));
        Assert.Equal("X-A: 1\r\n"u8, found.Response.Headers.Span);
    }

    /// <summary>One changed byte anywhere, or a file that is too short or too long, as after a crash.</summary>
    [Theory]
    [InlineData(500)]
    [InlineData(100_000)]
    public async Task Never_returns_a_damaged_file(int length)
    {
        byte[] body = Bytes(length);
        using (CacheZone zone = Open())
        {
            await StoreAsync(zone, "a", body);
        }

        string file = Files()[0];
        byte[] good = await File.ReadAllBytesAsync(file);
        var random = new Random(5);
        for (int i = 0; i < 100; i++)
        {
            byte[] bad = (byte[])good.Clone();
            if (i % 4 == 0)
            {
                bad = bad[..random.Next(bad.Length)];
            }
            else if (i % 4 == 1)
            {
                // What a file looks like whose last blocks never reached the disk.
                bad.AsSpan(random.Next(bad.Length)).Clear();
                if (bad.AsSpan().SequenceEqual(good))
                {
                    continue;
                }
            }
            else
            {
                // The first bytes matter most, so they are hit more often.
                bad[random.Next(i % 4 == 2 ? 200 : bad.Length)] ^= (byte)(1 << random.Next(8));
            }

            await File.WriteAllBytesAsync(file, bad);
            using CacheZone zone = Open();
            await LoadedAsync(zone);
            Assert.Null(await LoadAsync(zone, "a"));
            Assert.Empty(Files());
        }
    }

    [Fact]
    public async Task Cleans_up_after_a_crash()
    {
        using (CacheZone zone = Open())
        {
            await StoreAsync(zone, "a", Bytes(100));
        }

        string file = Files()[0];
        await File.WriteAllTextAsync(file[..^1] + "0.tmp", "half");
        string other = Path.Combine(_folder, "readme.txt");
        await File.WriteAllTextAsync(other, "not ours");
        await Task.Delay(50);
        using CacheZone again = Open();
        await LoadedAsync(again);
        Assert.Equal([file, other], Files().Order());
    }

    [Fact]
    public async Task Only_one_server_can_use_a_folder()
    {
        using CacheZone zone = Open();
        await LoadedAsync(zone);
        Assert.Throws<IOException>(() => Open());
    }

    [Fact]
    public async Task A_response_stays_readable_while_it_is_replaced_and_deleted()
    {
        using CacheZone zone = Open();
        byte[] first = Bytes(200_000);
        byte[] second = Bytes(150_000, 2);
        byte[] key = "a"u8.ToArray();
        await StoreAsync(zone, "a", first);
        using CachedResponse old = (await zone.OpenAsync(CacheKey.Of(key), key))!;
        await StoreAsync(zone, "a", second);
        Assert.Equal(second, await LoadAsync(zone, "a"));
        zone.Invalidate(CacheKey.Of(key));
        Assert.Null(await LoadAsync(zone, "a"));
        Assert.Equal(first, await ReadAsync(old));
        Assert.Equal(0, zone.Count);
        Assert.Equal(0, zone.Bytes);
        old.Dispose();
        Assert.Empty(Files());
    }

    [Fact]
    public async Task Stays_within_its_size()
    {
        ZoneOptions options = Options with { MaxBytes = 500_000 };
        using CacheZone zone = Open(options);
        for (int i = 0; i < 50; i++)
        {
            await StoreAsync(zone, $"k{i}", Bytes(20_000, i));
        }

        await TestServer.Eventually(() => zone.Bytes <= options.MaxBytes, $"{zone.Bytes} bytes");
        Assert.True(zone.Evicted > 0);
        Assert.Equal(zone.Bytes, Files().Sum(f => new FileInfo(f).Length));
        Assert.InRange(zone.MemoryBytes, 0, options.MemoryBytes);
        Assert.NotNull(await LoadAsync(zone, "k49"));
    }

    [Fact]
    public async Task Stays_within_its_number_of_entries()
    {
        using CacheZone zone = Open(Options with { IndexBytes = 64 * ZoneOptions.BytesPerEntry });
        for (int i = 0; i < 500; i++)
        {
            await StoreAsync(zone, $"k{i}", Bytes(10));
        }

        Assert.InRange(zone.Count, 1, 64);
        Assert.Equal(zone.Count, Files().Length);
    }

    [Fact]
    public async Task Deletes_what_nobody_asks_for()
    {
        using CacheZone zone = Open(Options with { InactiveSeconds = 1 });
        await StoreAsync(zone, "a", Bytes(10));
        await TestServer.Eventually(
            () =>
            {
                zone.Use(zone.Options);
                return zone.Count == 0;
            },
            "still there");
        Assert.Empty(Files());
    }

    [Fact]
    public async Task Purges_by_key_prefix_and_tag()
    {
        using CacheZone zone = Open();
        await StoreAsync(zone, "http://a/x http://up/x", Bytes(10), " red blue ");
        await StoreAsync(zone, "http://a/xy http://up/xy", Bytes(100_000), " blue ");
        await StoreAsync(zone, "http://b/x http://up/x", Bytes(10), " reddish ");
        Assert.Equal(0, zone.Purge(PurgeKind.Key, "http://a/"u8));
        Assert.Equal(1, zone.Purge(PurgeKind.Key, "http://a/x"u8));
        Assert.Equal(0, zone.Purge(PurgeKind.Tag, "red"u8));
        Assert.Equal(1, zone.Purge(PurgeKind.Tag, "blue"u8));
        Assert.Equal(1, zone.Purge(PurgeKind.Prefix, "http://"u8));
        await StoreAsync(zone, "c", Bytes(10));
        Assert.Equal(1, zone.Purge(PurgeKind.All, default));
        Assert.Empty(Files());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Does_not_store_what_became_outdated_on_the_way(bool purge)
    {
        using CacheZone zone = Open();
        CacheKey key = CacheKey.Of("a"u8);
        Flight flight = zone.TryBegin(key, 5000, out _)!;
        var response = new StoredResponse { Status = 200, Key = "a"u8.ToArray() };
        using CacheFill fill = zone.TryFill(key, response, Minute, 2)!;
        Assert.True(await fill.TryAddAsync("ab"u8.ToArray()));
        if (purge)
        {
            zone.Purge(PurgeKind.All, default);
        }
        else
        {
            zone.Invalidate(key);
        }

        Assert.False(await zone.CommitAsync(fill, flight));
        zone.End(flight, FlightEnd.Failed);
        Assert.Null(await LoadAsync(zone, "a"));
        Assert.Empty(Files());
    }

    [Fact]
    public async Task A_thousand_requests_wait_for_one()
    {
        using CacheZone zone = Open();
        int fetched = 0;
        byte[][] all = await Task.WhenAll(Enumerable.Range(0, 1000).Select(_ => Task.Run(async () =>
        {
            while (true)
            {
                if (await LoadAsync(zone, "a") is { } body)
                {
                    return body;
                }

                if (zone.TryBegin(CacheKey.Of("a"u8), 5000, out Flight? other) is { } flight)
                {
                    if (await LoadAsync(zone, "a") is null)
                    {
                        Interlocked.Increment(ref fetched);
                        await Task.Delay(50);
                        await StoreAsync(zone, "a", Bytes(100), flight: flight);
                    }

                    zone.End(flight, FlightEnd.Stored);
                }
                else
                {
                    await CacheZone.WaitAsync(other!, 5000);
                }
            }
        })));
        Assert.Equal(1, fetched);
        Assert.All(all, b => Assert.Equal(100, b.Length));
    }

    /// <summary>The first responses of a folder create it, and must not fail because another one was faster.</summary>
    [Fact]
    public async Task New_folders_can_be_created_at_once()
    {
        const int Threads = 4;
        using var start = new Barrier(Threads);
        Task[] all = [.. Enumerable.Range(0, Threads).Select(n => Task.Factory.StartNew(
            () =>
            {
                for (int i = 0; i < 2000; i++)
                {
                    string path = Path.Combine(_folder, $"{i}", "a", $"{n}");
                    Assert.True(start.SignalAndWait(30_000));
                    ZoneFiles.Create(path, 0).Dispose();
                }
            },
            TestContext.Current.CancellationToken,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default))];
        await Task.WhenAll(all);
    }

    [Fact]
    public async Task Every_operation_at_once()
    {
        ZoneOptions options = Options with { MaxBytes = 3_000_000, MemoryBytes = 200_000 };
        using (CacheZone zone = Open(options))
        {
            await Task.WhenAll(Enumerable.Range(0, 6).Select(n => Task.Run(async () =>
            {
                var random = new Random(n);
                for (int i = 0; i < 400; i++)
                {
                    int id = random.Next(40);
                    switch (random.Next(10))
                    {
                        case < 3:
                            await StoreAsync(zone, $"k{id}", Bytes(id * 5000, id));
                            break;
                        case 3:
                            zone.Invalidate(CacheKey.Of(Encoding.ASCII.GetBytes($"k{id}")));
                            break;
                        case 4 when i % 20 == 0:
                            zone.Purge(PurgeKind.Prefix, "k1"u8);
                            break;
                        default:
                            // Whatever happens around it, a body belongs to its key and is complete.
                            if (await LoadAsync(zone, $"k{id}") is { } body)
                            {
                                Assert.Equal(Bytes(id * 5000, id), body);
                            }

                            break;
                    }
                }
            })));
            await TestServer.Eventually(() => zone.Bytes <= options.MaxBytes, "too large");
            Assert.Equal(zone.Count, Files().Length);
            Assert.Equal(zone.Bytes, Files().Sum(f => new FileInfo(f).Length));
        }
    }

    /// <summary>Keeps the messages, so a failed test can show them.</summary>
    private sealed class TextOutput : LogOutput
    {
        private readonly StringBuilder _all = new();

        public override string Name => "text";

        public override void Write(ReadOnlySpan<byte> bytes)
        {
            lock (_all)
            {
                _all.Append(Encoding.UTF8.GetString(bytes));
            }
        }

        public override string ToString()
        {
            lock (_all)
            {
                return _all.ToString();
            }
        }
    }
}
