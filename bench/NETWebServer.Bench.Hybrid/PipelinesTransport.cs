using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Connections;
using NETWebServer.Net;

namespace NETWebServer.Bench.Hybrid;

/// <summary>
/// Lets our connection code use a Kestrel connection. Received data is copied from Kestrel's pipe
/// to our buffer. A real product would avoid that copy, so the hybrid's results are slightly pessimistic.
/// </summary>
internal sealed class PipelinesTransport : Transport
{
    private readonly ConnectionContext _connection;
    private readonly PipeReader _input;
    private readonly PipeWriter _output;
    private volatile bool _closed;

    public PipelinesTransport(ConnectionContext connection)
    {
        _connection = connection;
        _input = connection.Transport.Input;
        _output = connection.Transport.Output;
        Client = ClientAddress.From(connection.RemoteEndPoint);
        Local = ClientAddress.From(connection.LocalEndPoint);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<IoResult> WaitForDataAsync()
    {
        try
        {
            ReadResult result = await _input.ReadAsync().ConfigureAwait(false);
            _input.AdvanceTo(result.Buffer.Start);
            return _closed || result.IsCanceled ? Failed(SocketError.OperationAborted) : new IoResult(0, SocketError.Success);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            return Failed(SocketError.ConnectionReset);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer)
    {
        try
        {
            ReadResult result = await _input.ReadAsync().ConfigureAwait(false);
            ReadOnlySequence<byte> data = result.Buffer.Slice(0, Math.Min(buffer.Length, result.Buffer.Length));
            data.CopyTo(buffer.Span);
            int count = (int)data.Length;
            _input.AdvanceTo(data.End);
            return _closed || result.IsCanceled ? Failed(SocketError.OperationAborted) : new IoResult(count, SocketError.Success);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            return Failed(SocketError.ConnectionReset);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data)
    {
        try
        {
            FlushResult result = await _output.WriteAsync(data).ConfigureAwait(false);
            return result.IsCompleted || result.IsCanceled ? Failed(SocketError.ConnectionReset) : new IoResult(data.Length, SocketError.Success);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            return Failed(SocketError.ConnectionReset);
        }
    }

    /// <summary>A pipe has two independent directions already.</summary>
    public override void AllowBothDirections()
    {
    }

    public override bool IsReadable(out bool ended) => ended = _closed;

    public override ValueTask ShutdownSendAsync()
    {
        _output.Complete();
        return default;
    }

    public override void Close()
    {
        _closed = true;
        _input.CancelPendingRead();
        _output.CancelPendingFlush();
    }

    public override void Abort()
    {
        _closed = true;
        _connection.Abort();
    }

    protected override void Dispose(bool disposing)
    {
        _output.Complete();
        _input.Complete();
        _ = _connection.DisposeAsync().AsTask();
    }

    private static IoResult Failed(SocketError error) => new(0, error);
}
