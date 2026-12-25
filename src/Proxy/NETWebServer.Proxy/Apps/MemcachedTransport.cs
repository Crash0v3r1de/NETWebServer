using System.Globalization;
using System.Text;
using NETWebServer.Net;
using NETWebServer.Protocols.Cgi;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>Turns the answer to one "get" into a response: 200 with the value, or 404.</summary>
internal sealed class MemcachedTransport(Transport inner) : Translator(inner)
{
    /// <summary>Carries the flags of the value to the code that writes the response headers.</summary>
    public static ReadOnlySpan<byte> FlagsHeader => "X-Accel-Memcached-Flags"u8;

    private static readonly byte[] End = "\r\nEND\r\n"u8.ToArray();

    private enum State
    {
        /// <summary>Between requests.</summary>
        Idle,
        Line,
        Value,
    }

    private readonly byte[] _line = new byte[MemcachedReply.MaxLineBytes];
    private readonly byte[] _trailer = new byte[End.Length];
    private State _state;
    private byte[] _key = [];
    private long _remaining;
    private int _trailerBytes;

    // The response head and the part of the value that came with the first line.
    private ReadOnlyMemory<byte> _ready;

    public override bool CanReuse => _state == State.Idle && _ready.IsEmpty && Problem is null;

    public override ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data)
    {
        if (_state == State.Idle && data.Span.StartsWith("get "u8))
        {
            _state = State.Line;
            _key = data.Span[4..^2].ToArray();
            _trailerBytes = 0;
        }

        return Inner.SendAsync(data);
    }

    public override async ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer)
    {
        if (_state == State.Line)
        {
            IoResult result = await ReadLineAsync().ConfigureAwait(false);
            if (!result.Ok)
            {
                return result;
            }
        }

        if (!_ready.IsEmpty)
        {
            int count = Math.Min(_ready.Length, buffer.Length);
            _ready[..count].CopyTo(buffer);
            _ready = _ready[count..];
            return new IoResult(count, default);
        }

        if (_state == State.Idle)
        {
            return default;
        }

        IoResult received = await Inner.ReceiveAsync(buffer).ConfigureAwait(false);
        if (!received.Ok || received.Bytes == 0)
        {
            return received.Ok ? Failed : received;
        }

        int length = (int)Math.Min(received.Bytes, _remaining);
        _remaining -= length;
        IoResult end = await FinishAsync(buffer[length..received.Bytes]).ConfigureAwait(false);
        return end.Ok ? new IoResult(length, default) : end;
    }

    private async ValueTask<IoResult> ReadLineAsync()
    {
        int received = 0;
        while (true)
        {
            IoResult result = await Inner.ReceiveAsync(_line.AsMemory(received)).ConfigureAwait(false);
            if (!result.Ok || result.Bytes == 0)
            {
                return result.Ok ? Failed : result;
            }

            received += result.Bytes;
            MemcachedStatus status = MemcachedReply.Read(_line.AsSpan(0, received), _key, out int consumed, out uint flags, out long length);
            switch (status)
            {
                case MemcachedStatus.NeedMore:
                    continue;
                case MemcachedStatus.NotFound when consumed == received:
                    _ready = "Status: 404\r\nContent-Length: 0\r\n\r\n"u8.ToArray();
                    _state = State.Idle;
                    return new IoResult(1, default);
                case MemcachedStatus.Found:
                    int early = (int)Math.Min(received - consumed, length);
                    byte[] head = Encoding.ASCII.GetBytes(string.Create(
                        CultureInfo.InvariantCulture, $"Content-Length: {length}\r\n{Encoding.ASCII.GetString(FlagsHeader)}: {flags}\r\n\r\n"));
                    _ready = (byte[])[.. head, .. _line.AsSpan(consumed, early)];
                    _remaining = length - early;
                    _state = State.Value;
                    IoResult end = await FinishAsync(_line.AsMemory((consumed + early)..received)).ConfigureAwait(false);
                    return end.Ok ? new IoResult(1, default) : end;
                default:
                    Problem = "it sent an answer that does not belong to the request";
                    return Failed;
            }
        }
    }

    /// <summary>
    /// After the last byte of the value, reads what must follow. The value is passed on only if it
    /// ends where it should.
    /// </summary>
    /// <param name="rest">What was received after the value.</param>
    private async ValueTask<IoResult> FinishAsync(ReadOnlyMemory<byte> rest)
    {
        if (_remaining > 0)
        {
            return new IoResult(1, default);
        }

        while (true)
        {
            if (rest.Length > End.Length - _trailerBytes || !End.AsSpan(_trailerBytes).StartsWith(rest.Span))
            {
                Problem = "a value does not have the length that was announced";
                return Failed;
            }

            _trailerBytes += rest.Length;
            if (_trailerBytes == End.Length)
            {
                _state = State.Idle;
                return new IoResult(1, default);
            }

            IoResult result = await Inner.ReceiveAsync(_trailer.AsMemory(_trailerBytes)).ConfigureAwait(false);
            if (!result.Ok || result.Bytes == 0)
            {
                return result.Ok ? Failed : result;
            }

            rest = _trailer.AsMemory(_trailerBytes, result.Bytes);
        }
    }
}
