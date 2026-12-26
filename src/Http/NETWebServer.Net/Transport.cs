using System.Net.Sockets;
using Microsoft.Win32.SafeHandles;

namespace NETWebServer.Net;

/// <summary>The outcome of one network operation. Zero bytes without an error means the client finished sending.</summary>
public readonly record struct IoResult(int Bytes, SocketError Error)
{
    public bool Ok => Error == SocketError.Success;
}

/// <summary>Whether a connection can be used, and otherwise why not.</summary>
/// <param name="Ok">Whether data can be exchanged.</param>
/// <param name="Problem">What went wrong. Null if the client just went away.</param>
public readonly record struct OpenResult(bool Ok, string? Problem);

/// <summary>
/// A byte stream to one client, or to a server behind the proxy. One operation may be in progress at
/// a time, or one in each direction after <see cref="AllowBothDirections"/>. <see cref="Close"/> and <see cref="Abort"/> may be called at any moment from any thread.
/// </summary>
public abstract class Transport : IDisposable
{
    public ClientAddress Client { get; protected init; }

    public ClientAddress Local { get; protected init; }

    /// <summary>Does what must happen before data can be exchanged, such as a TLS handshake. Call it once, first.</summary>
    public virtual ValueTask<OpenResult> OpenAsync() => new(new OpenResult(true, null));

    /// <summary>Waits until data has arrived or the client has closed, without holding a buffer.</summary>
    public abstract ValueTask<IoResult> WaitForDataAsync();

    public abstract ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer);

    /// <summary>May send less than everything; the caller continues with the rest.</summary>
    public abstract ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data);

    /// <summary>Whether <see cref="SendFile"/> works.</summary>
    public virtual bool SendsFiles => false;

    /// <summary>
    /// Sends some bytes and then part of a file without copying it, as far as that is possible
    /// without waiting. The result counts both. Zero is no error: <see cref="SendAsync"/> then waits.
    /// Call it only after something was received.
    /// </summary>
    public virtual IoResult SendFile(ReadOnlySpan<byte> before, SafeFileHandle file, long position, int count) => new(0, SocketError.Success);

    /// <summary>From now on one receive and one send may be in progress together. Call it between operations.</summary>
    public abstract void AllowBothDirections();

    /// <summary>
    /// Whether something can be read without waiting: data, the end or an error. It may be called
    /// from any thread.
    /// </summary>
    /// <param name="ended">Whether it is certain that no more data will come.</param>
    public abstract bool IsReadable(out bool ended);

    /// <summary>Tells the client that nothing more will be sent. Data can still be received.</summary>
    public abstract ValueTask ShutdownSendAsync();

    /// <summary>Closes normally and ends any operation in progress with an error.</summary>
    public abstract void Close();

    /// <summary>Resets the connection, dropping unsent data, and ends any operation in progress with an error.</summary>
    public abstract void Abort();

    /// <summary>Closes and frees everything. Call it only when no operation is in progress.</summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected abstract void Dispose(bool disposing);
}
