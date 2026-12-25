using System.Net;
using System.Text;
using System.Text.Json;
using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy.Tests;

/// <summary>Which server a group chooses. No connections are made.</summary>
public sealed class BalancingTests : IDisposable
{
    private readonly TimerWheel _timers = new(startThread: false);
    private readonly UpstreamServices _services;

    public BalancingTests()
    {
        var budget = new MemoryBudget(64 << 20);
        _services = new UpstreamServices(new BufferPool(budget), budget, _timers, new ErrorLog(null, LogLevel.Error), new byte[32]);
    }

    public void Dispose() => _timers.Dispose();

    public static TheoryData<string> Scenarios => [.. Recorded().Select(s => s.GetProperty("name").GetString()!)];

    /// <summary>nginx was asked the same. <c>tests/nginx-compare/compare_balancing.py</c> makes the file.</summary>
    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task Chooses_like_nginx(string name)
    {
        JsonElement scenario = Recorded().Single(s => s.GetProperty("name").GetString() == name);
        string method = scenario.GetProperty("method").GetString()!;
        using var group = new UpstreamGroup(new UpstreamSettings("app", [.. scenario.GetProperty("servers").EnumerateArray().Select(ReadServer)])
        {
            Method = method switch
            {
                "" => BalancingMethod.RoundRobin,
                "least_conn" => BalancingMethod.LeastConnections,
                "ip_hash" => BalancingMethod.ClientAddress,
                "hash $request_uri" => BalancingMethod.Hash,
                "hash $request_uri consistent" => BalancingMethod.ConsistentHash,
                _ => throw new InvalidDataException(method),
            },
        }, _services);
        var held = new Dictionary<int, (Choice Choice, Peer Peer)>();
        int number = 0;
        foreach (JsonElement step in scenario.GetProperty("steps").EnumerateArray())
        {
            if (step.TryGetProperty("release", out JsonElement released))
            {
                if (held.Remove(released.GetInt32(), out (Choice Choice, Peer Peer) old))
                {
                    group.Release(old.Choice, old.Peer, new Outcome(false, false));
                }

                number++;
                continue;
            }

            var choice = new Choice { Key = step.TryGetProperty("key", out JsonElement key) ? KeyOf(key.GetString()!) : default };
            var chosen = new List<int>();
            while (await group.SelectAsync(choice) is { } peer)
            {
                chosen.Add(((IPEndPoint)peer.Address).Port);

                // Nothing listened on these ports.
                bool isDead = chosen[^1] >= 18107;
                if (!isDead && step.TryGetProperty("hold", out _))
                {
                    held.Add(number, (choice, peer));
                    break;
                }

                group.Release(choice, peer, new Outcome(isDead, isDead));
                if (!isDead)
                {
                    break;
                }
            }

            int[] expected = [.. step.GetProperty("servers").EnumerateArray().Select(p => p.GetInt32())];
            Assert.True(expected.SequenceEqual(chosen), $"request {number}: nginx {string.Join(", ", expected)}, ours {string.Join(", ", chosen)}");
            number++;
        }
    }

    [Theory]
    [InlineData(BalancingMethod.Random)]
    [InlineData(BalancingMethod.RandomLeastConnections)]
    public async Task Random_choices_follow_the_weights(BalancingMethod method)
    {
        using UpstreamGroup group = Group(s => s with { Method = method }, Server(1) with { Weight = 3 }, Server(2), Server(3) with { IsDown = true });
        int first = 0;
        for (int i = 0; i < 4000; i++)
        {
            first += await OnceAsync(group) == 1 ? 1 : 0;
        }

        Assert.InRange(first, 2800, 3200);
    }

    [Fact]
    public async Task Fast_servers_get_more_requests()
    {
        using UpstreamGroup group = Group(s => s with { Method = BalancingMethod.LeastTimeToHead }, Server(1), Server(2));
        int fast = 0;
        for (int i = 0; i < 100; i++)
        {
            var choice = new Choice();
            Peer peer = (await group.SelectAsync(choice))!;
            bool isFirst = PortOf(peer) == 1;
            fast += isFirst ? 1 : 0;
            group.Release(choice, peer, new Outcome(false, false, isFirst ? 5 : 500, isFirst ? 5 : 500));
        }

        Assert.InRange(fast, 95, 99);
    }

    [Fact]
    public async Task A_client_with_a_token_stays()
    {
        using UpstreamGroup group = Group(s => s with { IsSticky = true }, Server(1), Server(2) with { IsDraining = true }, Server(3));
        Peer draining = PeerOf(group, 2);
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(2, await OnceAsync(group, new Choice { Token = draining.Token }));
        }

        // Nobody else gets there, and values that are made up are ignored.
        byte[] wrong = draining.Token.ToArray();
        wrong[3] ^= 1;
        for (int i = 0; i < 10; i++)
        {
            Assert.NotEqual(2, await OnceAsync(group, new Choice { Token = i % 2 == 0 ? wrong : default }));
        }

        Assert.Equal(22, draining.Token.Length);
        Assert.NotEqual(draining.Token.ToArray(), PeerOf(group, 1).Token.ToArray());
    }

    [Fact]
    public async Task The_breaker_opens_tries_once_and_closes()
    {
        var breaker = new CircuitBreakerSettings(50, 10, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(300), 50);
        using UpstreamGroup group = Group(s => s with { Breaker = breaker }, Server(1), Server(2), Server(3));

        // Two servers answer every request with an error, but only one of three may be taken out.
        bool isBroken = true;
        for (int i = 0; i < 200; i++)
        {
            await RequestAsync(p => isBroken && p != 3);
        }

        Assert.Single(group.Statistics, s => s.IsOpen);
        int open = group.Statistics.ToList().FindIndex(s => s.IsOpen) + 1;
        for (int i = 0; i < 20; i++)
        {
            Assert.NotEqual(open, await RequestAsync(p => isBroken && p != 3));
        }

        // After its time one request at a time may try it.
        isBroken = false;
        await Task.Delay(400, TestContext.Current.CancellationToken);
        var trials = new List<(Choice Choice, Peer Peer)>();
        for (int i = 0; i < 9; i++)
        {
            var choice = new Choice();
            trials.Add((choice, (await group.SelectAsync(choice))!));
        }

        Assert.Single(trials, t => PortOf(t.Peer) == open);
        trials.ForEach(t => group.Release(t.Choice, t.Peer, new Outcome(false, false)));
        Assert.DoesNotContain(group.Statistics, s => s.IsOpen);

        async Task<int> RequestAsync(Func<int, bool> fails)
        {
            var choice = new Choice();
            Peer peer = (await group.SelectAsync(choice))!;
            group.Release(choice, peer, new Outcome(false, fails(PortOf(peer))));
            return PortOf(peer);
        }
    }

    [Fact]
    public async Task A_server_that_works_again_starts_slowly()
    {
        UpstreamServer slow = Server(1) with { SlowStart = TimeSpan.FromSeconds(60), FailTimeout = TimeSpan.FromMilliseconds(50) };
        using UpstreamGroup group = Group(s => s, slow, Server(2));
        var choice = new Choice();
        Peer peer = (await group.SelectAsync(choice))!;
        Assert.Equal(1, PortOf(peer));
        group.Release(choice, peer, new Outcome(true, true));
        await Task.Delay(120, TestContext.Current.CancellationToken);
        int count = 0;
        for (int i = 0; i < 100; i++)
        {
            count += await OnceAsync(group) == 1 ? 1 : 0;
        }

        // Without the slow start it would be half of them.
        Assert.InRange(count, 1, 5);
    }

    [Fact]
    public async Task The_retry_budget_has_an_end()
    {
        using UpstreamGroup group = Group(s => s with { RetryBudget = new RetryBudgetSettings(20, 5) }, Server(1), Server(2));
        for (int i = 0; i < 50; i++)
        {
            await OnceAsync(group);
        }

        Assert.Equal(15, Enumerable.Range(0, 100).Count(_ => group.TryRetry()));
        Assert.Equal((15, 85), (group.Retries, group.RefusedRetries));
    }

    private static UpstreamServer Server(int port) => new($"127.0.0.1:{port}", new IPEndPoint(IPAddress.Loopback, port), "127.0.0.1", port);

    private static UpstreamServer ReadServer(JsonElement json)
    {
        int port = json.GetProperty("port").GetInt32();
        return Server(port) with
        {
            Weight = Number("weight", 1),
            MaxConnections = Number("max_conns", 0),
            MaxFails = Number("max_fails", 1),
            FailTimeout = TimeSpan.FromHours(1),
            IsDown = json.TryGetProperty("down", out _),
            IsBackup = json.TryGetProperty("backup", out _),
        };

        int Number(string name, int other) => json.TryGetProperty(name, out JsonElement value) ? value.GetInt32() : other;
    }

    private static List<JsonElement> Recorded() =>
        [.. JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "nginx-balancing.json"))).RootElement.EnumerateArray()];

    private static byte[] KeyOf(string key) =>
        key.StartsWith('/') ? Encoding.ASCII.GetBytes(key) : IPAddress.Parse(key).GetAddressBytes() is { Length: 4 } v4 ? v4[..3] : IPAddress.Parse(key).GetAddressBytes();

    private static int PortOf(Peer peer) => ((IPEndPoint)peer.Address).Port;

    private static async Task<int> OnceAsync(UpstreamGroup group, Choice? choice = null)
    {
        choice ??= new Choice();
        Peer peer = (await group.SelectAsync(choice))!;
        group.Release(choice, peer, new Outcome(false, false));
        return PortOf(peer);
    }

    private static Peer PeerOf(UpstreamGroup group, int port) => group.Peers.Single(p => PortOf(p) == port);

    private UpstreamGroup Group(Func<UpstreamSettings, UpstreamSettings> change, params UpstreamServer[] servers) =>
        new(change(new UpstreamSettings("app", servers)), _services);
}
