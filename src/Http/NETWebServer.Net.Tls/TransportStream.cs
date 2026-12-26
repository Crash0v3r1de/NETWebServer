using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace NETWebServer.Net.Tls;

/// <summary>
/// Shows a transport as a stream. Network errors end the stream instead of throwing, because clients
/// can cause them at will and exceptions are expensive. <see cref="Error"/> tells what happened.
/// </summary>
internal sealed class TransportStream(Transport transport) : Stream
{
    public SocketError Error { get; private set; } = SocketError.Success;

    /// <summary>Held by the reader. It is let go while the reader waits for the network. Null during the handshake.</summary>
    public SemaphoreSlim? Decrypting { get; set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Error != SocketError.Success)
        {
            return 0;
        }

        SemaphoreSlim? decrypting = Decrypting;
        decrypting?.Release();
        IoResult result;
        try
        {
            result = await (buffer.IsEmpty ? transport.WaitForDataAsync() : transport.ReceiveAsync(buffer)).ConfigureAwait(false);
        }
        finally
        {
            if (decrypting is not null)
            {
                await decrypting.WaitAsync().ConfigureAwait(false);
            }
        }

        if (!result.Ok)
        {
            Error = result.Error;
            return 0;
        }

        return result.Bytes;
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (!buffer.IsEmpty && Error == SocketError.Success)
        {
            IoResult result = await transport.SendAsync(buffer).ConfigureAwait(false);
            if (!result.Ok || result.Bytes == 0)
            {
                Error = result.Ok ? SocketError.ConnectionReset : result.Error;
                return;
            }

            buffer = buffer[result.Bytes..];
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}
