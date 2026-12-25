using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;
using NETWebServer.Platform;

namespace NETWebServer.Net;

/// <summary>The address of a named pipe on this computer. Windows only.</summary>
/// <param name="name">The name without <c>\\.\pipe\</c>.</param>
/// <param name="owners">Security identifiers of the accounts that may have created it.</param>
public sealed class PipeEndPoint(string name, IReadOnlyList<string> owners) : EndPoint
{
    public string Name { get; } = name;

    public IReadOnlyList<string> Owners { get; } = owners;

    public override string ToString() => $"pipe:{Name}";
}

/// <summary>A connection through a named pipe.</summary>
[SupportedOSPlatform("windows")]
public sealed class PipeTransport : Transport
{
    private const int FirstDelayMs = 2;
    private const int LongestDelayMs = 50;

    private readonly NamedPipeClientStream _stream;
    private readonly SafePipeHandle _handle;

    private PipeTransport(SafePipeHandle handle)
    {
        _handle = handle;
        _stream = new NamedPipeClientStream(PipeDirection.InOut, isAsync: true, isConnected: true, handle);
    }

    /// <summary>Connects. While every server end is in use it tries again until the time is up.</summary>
    public static async ValueTask<(PipeTransport? Transport, PipeError Error)> ConnectAsync(PipeEndPoint address, long timeoutMs)
    {
        ArgumentNullException.ThrowIfNull(address);
        long end = Environment.TickCount64 + timeoutMs;
        int delay = FirstDelayMs;
        while (true)
        {
            if (LocalPipe.TryConnect(address.Name, address.Owners, out PipeError error) is { } handle)
            {
                return (new PipeTransport(handle), PipeError.None);
            }

            // Callers do not open more connections than there are workers, so this is only the
            // moment in which one worker replaces another.
            long left = end - Environment.TickCount64;
            if (error != PipeError.Busy || left <= 0)
            {
                return (null, error);
            }

            await Task.Delay((int)Math.Min(delay, left)).ConfigureAwait(false);
            delay = Math.Min(delay * 2, LongestDelayMs);
        }
    }

    public override ValueTask<IoResult> WaitForDataAsync() => ReceiveAsync(Memory<byte>.Empty);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer)
    {
        try
        {
            return new IoResult(await _stream.ReadAsync(buffer).ConfigureAwait(false), SocketError.Success);
        }
        catch (Exception e) when (IsBroken(e))
        {
            return new IoResult(0, SocketError.ConnectionReset);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data)
    {
        try
        {
            await _stream.WriteAsync(data).ConfigureAwait(false);
            return new IoResult(data.Length, SocketError.Success);
        }
        catch (Exception e) when (IsBroken(e))
        {
            return new IoResult(0, SocketError.ConnectionReset);
        }
    }

    public override void AllowBothDirections()
    {
        // The stream keeps the operations of both directions apart already.
    }

    public override bool IsReadable(out bool ended)
    {
        ended = true;
        try
        {
            return _handle.IsClosed || LocalPipe.IsReadable(_handle, out ended);
        }
        catch (ObjectDisposedException)
        {
            return true;
        }
    }

    /// <summary>Pipes have no end for one direction. Protocols that are used here mark the end themselves.</summary>
    public override ValueTask ShutdownSendAsync() => default;

    public override void Close() => _stream.Dispose();

    public override void Abort() => _stream.Dispose();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stream.Dispose();
        }
    }

    private static bool IsBroken(Exception e) =>
        e is IOException or ObjectDisposedException or OperationCanceledException or InvalidOperationException or UnauthorizedAccessException;
}
