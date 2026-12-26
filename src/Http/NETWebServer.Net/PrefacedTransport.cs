using System.Net.Sockets;
using Microsoft.Win32.SafeHandles;

namespace NETWebServer.Net;

/// <summary>Gives back bytes that were read too early, and then continues with the connection they came from.</summary>
public sealed class PrefacedTransport : Transport
{
    private readonly Transport _inner;
    private ReadOnlyMemory<byte> _early;

    public PrefacedTransport(Transport inner, ReadOnlyMemory<byte> early)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _early = early;
        Client = inner.Client;
        Local = inner.Local;
    }

    public override ValueTask<IoResult> WaitForDataAsync() =>
        _early.IsEmpty ? _inner.WaitForDataAsync() : new ValueTask<IoResult>(new IoResult(0, SocketError.Success));

    public override ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer)
    {
        if (_early.IsEmpty)
        {
            return _inner.ReceiveAsync(buffer);
        }

        int count = Math.Min(buffer.Length, _early.Length);
        _early[..count].CopyTo(buffer);
        _early = _early[count..];
        return new ValueTask<IoResult>(new IoResult(count, SocketError.Success));
    }

    public override ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data) => _inner.SendAsync(data);

    public override bool SendsFiles => _inner.SendsFiles;

    public override IoResult SendFile(ReadOnlySpan<byte> before, SafeFileHandle file, long position, int count) =>
        _inner.SendFile(before, file, position, count);

    public override void AllowBothDirections() => _inner.AllowBothDirections();

    public override bool IsReadable(out bool ended)
    {
        ended = false;
        return !_early.IsEmpty || _inner.IsReadable(out ended);
    }

    public override ValueTask ShutdownSendAsync() => _inner.ShutdownSendAsync();

    public override void Close() => _inner.Close();

    public override void Abort() => _inner.Abort();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }
    }
}
