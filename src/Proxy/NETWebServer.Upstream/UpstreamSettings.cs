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

    /// <summary>Looks up <see cref="Host"/>.</summary>
    public INameResolver? Resolver { get; init; }
}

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
}

/// <summary>What connections to other servers need from the process.</summary>
public sealed record UpstreamServices(BufferPool Buffers, MemoryBudget Budget, TimerWheel Timers, ErrorLog Log);
