using System.Security.Cryptography;
using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Net.Tls;
using NETWebServer.Store;

namespace NETWebServer.Http;

/// <summary>The parts of the server that handlers may use while they handle a request.</summary>
public sealed record HttpServices(BufferPool Buffers, MemoryBudget Budget, ErrorLog Log, TimerWheel Timers)
{
    /// <summary>The counters of request limits. They outlive a configuration.</summary>
    public ZoneRegistry Zones { get; } = new(Budget);

    public ServerMetrics Metrics { get; } = new();

    /// <summary>Random bytes that nobody else knows, for proofs that are given to clients. They end with the process.</summary>
    public ReadOnlyMemory<byte> Secret { get; } = RandomNumberGenerator.GetBytes(32);

    /// <summary>Limits the TLS handshakes of all listeners together.</summary>
    public HandshakeGate Handshakes { get; } = new(Math.Clamp(Environment.ProcessorCount * 64, 256, 4096));
}

/// <summary>
/// Something a configuration needs only while it serves requests, for example memory. A handler
/// attaches it with <see cref="HandlerSet.Attach"/>. It is activated once and disposed once.
/// </summary>
public interface IServerResource : IDisposable
{
    /// <exception cref="ResourceException">The configuration cannot be used.</exception>
    void Activate(HttpServices services);
}

/// <summary>Something attached with <see cref="HandlerSet.Attach"/> that has numbers for monitoring.</summary>
public interface IMetricsSource
{
    void WriteMetrics(MetricsText text);
}

/// <summary>A configuration is valid but cannot run here, for example because memory is short.</summary>
public sealed class ResourceException(string message) : Exception(message);

/// <summary>What a limit decided about a request.</summary>
public enum LimitStatus
{
    /// <summary>No limit has looked at it.</summary>
    None,
    Passed,
    Delayed,
    Rejected,
    DelayedDryRun,
    RejectedDryRun,
}

/// <summary>Work that must happen when a request has ended, for example giving back a counted place.</summary>
public interface IRequestCleanup
{
    /// <summary>Runs once for each time it was added. It must not fail.</summary>
    void RequestEnded(HttpExchange exchange);
}

/// <summary>Changes a response's status or headers just before they are sent.</summary>
public interface IHeadFilter
{
    void OnHead(HttpExchange exchange);
}

/// <summary>The order of head filters. Features cannot change it.</summary>
public enum FilterOrder
{
    Headers,
    Compression,
}

/// <summary>Turns a response body into another form, piece by piece. One object serves one response.</summary>
public interface IBodyEncoder : IDisposable
{
    /// <summary>
    /// Encodes a piece. The result is valid until the next call. It may be empty, because encoders
    /// hold bytes back to compress better.
    /// </summary>
    /// <param name="data">The next bytes of the body. It may be empty.</param>
    /// <param name="last">Whether the body ends here.</param>
    ReadOnlyMemory<byte> Encode(ReadOnlyMemory<byte> data, bool last);
}
