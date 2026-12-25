using System.Net;
using NETWebServer.Core;
using NETWebServer.Logging;

namespace NETWebServer.Upstream;

/// <summary>One <c>server</c> of a group.</summary>
/// <param name="Name">As written in the configuration.</param>
/// <param name="Address">The address, or null if <paramref name="Host"/> must be looked up.</param>
/// <param name="Host">The name to look up.</param>
/// <param name="Port">The port for the addresses that are found.</param>
public sealed record UpstreamServer(string Name, EndPoint? Address, string Host, int Port)
{
    public int Weight { get; init; } = 1;

    /// <summary>The most requests at the same time, or zero for no limit.</summary>
    public int MaxConnections { get; init; }

    /// <summary>After this many failures within <see cref="FailTimeout"/> the server is left alone for the same time. Zero never does that.</summary>
    public int MaxFails { get; init; } = 1;

    public TimeSpan FailTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Whether it is used only when no other server can be.</summary>
    public bool IsBackup { get; init; }

    public bool IsDown { get; init; }

    /// <summary>Whether only requests of clients that already belong to it are sent there, so that it can be taken away.</summary>
    public bool IsDraining { get; init; }

    /// <summary>How long the share of requests grows after the server was unavailable. Zero gives it everything at once.</summary>
    public TimeSpan SlowStart { get; init; }

    /// <summary>Looks up <see cref="Host"/>.</summary>
    public INameResolver? Resolver { get; init; }
}

/// <summary>How a group chooses the server for a request.</summary>
public enum BalancingMethod
{
    RoundRobin,
    LeastConnections,

    /// <summary>The server that has answered fastest, by the time until the response began.</summary>
    LeastTimeToHead,

    /// <summary>The same by the time until the response was complete.</summary>
    LeastTimeToEnd,

    /// <summary>The same server for the same client network.</summary>
    ClientAddress,

    /// <summary>The same server for the same key.</summary>
    Hash,

    /// <summary>The same, but only few keys move when a server is added or removed.</summary>
    ConsistentHash,
    Random,

    /// <summary>The better one of two random servers.</summary>
    RandomLeastConnections,
    RandomLeastTimeToHead,
    RandomLeastTimeToEnd,
}

/// <summary>When a server that answers with errors gets no more requests for a while.</summary>
/// <param name="ErrorPercent">The share of failed requests that is too much.</param>
/// <param name="MinRequests">Fewer requests than this within the window say nothing.</param>
/// <param name="Window">The time that is looked at.</param>
/// <param name="OpenTime">How long the server is left alone. It doubles each time that this did not help.</param>
/// <param name="MaxEjectedPercent">The largest share of the servers that may be unavailable because of this.</param>
public sealed record CircuitBreakerSettings(int ErrorPercent, int MinRequests, TimeSpan Window, TimeSpan OpenTime, int MaxEjectedPercent);

/// <summary>How many requests may be sent a second time, so that a failure does not multiply the load.</summary>
/// <param name="Percent">The share of all requests in the last ten seconds.</param>
/// <param name="Minimum">What is allowed in that time in any case.</param>
public sealed record RetryBudgetSettings(int Percent, int Minimum);

/// <summary>A group of servers that do the same work.</summary>
public sealed record UpstreamSettings(string Name, IReadOnlyList<UpstreamServer> Servers)
{
    /// <summary>The most idle connections that are kept open, for all servers together.</summary>
    public int MaxIdle { get; init; } = 32;

    /// <summary>How long an unused connection stays open.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public int RequestsPerConnection { get; init; } = 1000;

    /// <summary>A connection older than this is not used for another request.</summary>
    public TimeSpan MaxAge { get; init; } = TimeSpan.FromHours(1);

    /// <summary>How many requests may wait while every server has reached <see cref="UpstreamServer.MaxConnections"/>.</summary>
    public int QueueLength { get; init; }

    public TimeSpan QueueTimeout { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The status for clients when no server can take a request.</summary>
    public int BusyStatus { get; init; } = 502;

    public BalancingMethod Method { get; init; }

    public CircuitBreakerSettings? Breaker { get; init; }

    /// <summary>Null allows any number of retries.</summary>
    public RetryBudgetSettings? RetryBudget { get; init; } = new(20, 100);

    public HealthCheckSettings? HealthCheck { get; init; }

    /// <summary>Whether a client keeps its server, with <see cref="Peer.Token"/> as proof.</summary>
    public bool IsSticky { get; init; }

    /// <summary>The secret behind the tokens. Null uses <see cref="UpstreamServices.Secret"/>, which ends with the process.</summary>
    public ReadOnlyMemory<byte>? StickyKey { get; init; }
}

/// <summary>What connections to other servers need from the process.</summary>
/// <param name="Buffers">For requests and responses.</param>
/// <param name="Budget">Pays for connections and buffers.</param>
/// <param name="Timers">For every wait.</param>
/// <param name="Log">Tells about servers that fail or work again.</param>
/// <param name="Secret">Random bytes that nobody outside the process knows.</param>
public sealed record UpstreamServices(BufferPool Buffers, MemoryBudget Budget, TimerWheel Timers, ErrorLog Log, ReadOnlyMemory<byte> Secret);
