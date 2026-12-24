using NETWebServer.Core;
using NETWebServer.Logging;

namespace NETWebServer.Http;

/// <summary>The parts of the server that handlers may use while they handle a request.</summary>
public sealed record HttpServices(BufferPool Buffers, MemoryBudget Budget, ErrorLog Log);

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
