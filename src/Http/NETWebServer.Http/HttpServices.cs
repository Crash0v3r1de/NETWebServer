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

    /// <summary>Other things that outlive a configuration.</summary>
    public SharedResources Shared { get; } = new();

    public ServerMetrics Metrics { get; } = new();

    /// <summary>For what the server asks itself.</summary>
    internal RequestPipeline SubRequests { get; } = new(Log);

    /// <summary>Random bytes that nobody else knows, for proofs that are given to clients. They end with the process.</summary>
    public ReadOnlyMemory<byte> Secret { get; } = RandomNumberGenerator.GetBytes(32);

    /// <summary>Limits the TLS handshakes of all listeners together.</summary>
    public HandshakeGate Handshakes { get; } = new(Math.Clamp(Environment.ProcessorCount * 64, 256, 4096));
}

/// <summary>Things that several configurations may use at the same time, such as a folder. The last user closes them.</summary>
public sealed class SharedResources
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (IDisposable Resource, int Users)> _all = [];

    /// <summary>Those of one kind that are in use now.</summary>
    public IReadOnlyList<T> All<T>()
    {
        lock (_lock)
        {
            return [.. _all.Values.Select(r => r.Resource).OfType<T>()];
        }
    }

    /// <summary>Finds something by its name, or creates it.</summary>
    public T Acquire<T>(string name, Func<T> create)
        where T : IDisposable
    {
        ArgumentNullException.ThrowIfNull(create);
        lock (_lock)
        {
            (IDisposable resource, int users) = _all.TryGetValue(name, out (IDisposable, int) found) ? found : (create(), 0);
            _all[name] = (resource, users + 1);
            return (T)resource;
        }
    }

    /// <summary>Call this once for each successful <see cref="Acquire"/>.</summary>
    public void Release(string name)
    {
        lock (_lock)
        {
            (IDisposable resource, int users) = _all[name];
            if (users > 1)
            {
                _all[name] = (resource, users - 1);
                return;
            }

            _all.Remove(name);

            // Inside the lock, so that nobody opens it again before it is closed.
            resource.Dispose();
        }
    }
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

/// <summary>Looks at a request body while a handler reads it.</summary>
public interface IBodyTap
{
    /// <param name="exchange">The request.</param>
    /// <param name="data">The next part, or nothing at the end. It is valid only during the call.</param>
    void OnBody(HttpExchange exchange, ReadOnlySpan<byte> data);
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
