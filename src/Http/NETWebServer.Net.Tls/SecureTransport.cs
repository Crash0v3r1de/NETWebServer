using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using NETWebServer.Core;

namespace NETWebServer.Net.Tls;

/// <summary>An encrypted connection on top of another transport, in either role.</summary>
public abstract class SecureTransport : Transport
{
    /// <summary>
    /// Measured idle cost on top of the plain connection after a response of 64 KB, rounded up. Most of
    /// it is native memory. On Linux it is 17 KB less while all responses were small.
    /// </summary>
    public static readonly int BytesPerConnection = OperatingSystem.IsWindows() ? 12 * 1024 : 48 * 1024;

    /// <summary>The most data in one TLS record. SslStream sends each record on its own anyway.</summary>
    private const int MaxRecordBytes = 16 * 1024;

    private readonly TransportStream _stream;

    /// <summary>
    /// Held while SslStream may be decrypting, but not while it waits for the network. SslStream locks
    /// reading and writing against each other, but not the end of sending, and OpenSSL breaks its
    /// memory when that happens on another thread at the same time.
    /// </summary>
    private readonly SemaphoreSlim _decrypting = new(1, 1);
    private MemoryBudget? _charged;

    private protected SecureTransport(Transport inner, Func<Stream, SslStream> create)
    {
        ArgumentNullException.ThrowIfNull(inner);
        Inner = inner;
        _stream = new TransportStream(inner);
        Ssl = create(_stream);
        Client = inner.Client;
        Local = inner.Local;
    }

    private protected Transport Inner { get; }

    private protected SslStream Ssl { get; }

    /// <summary>Whether the handshake has succeeded.</summary>
    private protected bool IsOpen { get; set; }

    private protected SocketError StreamError => _stream.Error;

    private SocketError Failure => _stream.Error == SocketError.Success ? SocketError.ConnectionReset : _stream.Error;

    public override ValueTask<IoResult> WaitForDataAsync() => ReceiveAsync(Memory<byte>.Empty);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer)
    {
        await _decrypting.WaitAsync().ConfigureAwait(false);
        _stream.Decrypting = _decrypting;
        try
        {
            int count = await Ssl.ReadAsync(buffer).ConfigureAwait(false);
            return new IoResult(count, _stream.Error);
        }
        catch (Exception e) when (e is IOException or AuthenticationException or ObjectDisposedException or InvalidOperationException)
        {
            return new IoResult(0, Failure);
        }
        finally
        {
            _decrypting.Release();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data)
    {
        // One record at a time, so that after a failure the bytes counted as sent are really sent.
        int count = Math.Min(data.Length, MaxRecordBytes);
        try
        {
            await Ssl.WriteAsync(data[..count]).ConfigureAwait(false);
            return _stream.Error == SocketError.Success ? new IoResult(count, SocketError.Success) : new IoResult(0, _stream.Error);
        }
        catch (Exception e) when (e is IOException or AuthenticationException or ObjectDisposedException or InvalidOperationException)
        {
            return new IoResult(0, Failure);
        }
    }

    public override void AllowBothDirections() => Inner.AllowBothDirections();

    public override bool IsReadable(out bool ended) => Inner.IsReadable(out ended);

    public override async ValueTask ShutdownSendAsync()
    {
        if (IsOpen)
        {
            try
            {
                // Tells the client that the response was not cut off by somebody in between.
                Task sending;
                await _decrypting.WaitAsync().ConfigureAwait(false);
                try
                {
                    // OpenSSL is done when this returns. Only the network may still take time.
                    sending = Ssl.ShutdownAsync();
                }
                finally
                {
                    _decrypting.Release();
                }

                await sending.ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or AuthenticationException or CryptographicException or ObjectDisposedException or InvalidOperationException)
            {
                // The client is already gone, or broke the rules of TLS.
            }
        }

        await Inner.ShutdownSendAsync().ConfigureAwait(false);
    }

    public override void Close() => Inner.Close();

    public override void Abort() => Inner.Abort();

    /// <summary>Takes the memory for the connection. It is given back at the end.</summary>
    private protected bool TryCharge(MemoryBudget budget)
    {
        if (!budget.TryCharge(MemoryUse.Tls, BytesPerConnection))
        {
            return false;
        }

        _charged = budget;
        return true;
    }

    /// <summary>Why a handshake failed.</summary>
    private protected string Describe(Exception e) =>
        _stream.Error != SocketError.Success ? "the connection was closed" : (e.InnerException ?? e).Message;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            Ssl.Dispose();
            _stream.Dispose();
            Inner.Dispose();
            _charged?.Release(MemoryUse.Tls, BytesPerConnection);
            _charged = null;
        }
    }
}
