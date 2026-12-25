using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using NETWebServer.Net;
using NETWebServer.Platform;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Http.Server.Tests;

/// <summary>Sends requests on new streams, some at a time, and measures allocation between two of them.</summary>
internal sealed class Http2ReplayTransport : Transport
{
    private readonly Lock _gate = new();
    private readonly Signal _answered = new();
    private readonly byte[] _block = Http2RawClient.Request(1, "/hello", "GET", true, "user-agent: test", "accept: */*")[Http2FrameHeader.Size..];
    private readonly int _streams;
    private readonly int _from;
    private readonly int _to;
    private bool _started;
    private bool _waiting;
    private bool _ended;
    private int _sent;
    private int _answers;
    private long _before;

    public Http2ReplayTransport(int streams, int from, int to)
    {
        _streams = streams;
        _from = from;
        _to = to;
        Client = ClientAddress.From(new IPEndPoint(IPAddress.Loopback, 1));
        Local = Client;
    }

    public TaskCompletionSource<long> Allocated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Waits until every request so far has its answer.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<IoResult> WaitForDataAsync()
    {
        while (true)
        {
            ValueTask<bool> answered;
            lock (_gate)
            {
                if (_answers == _sent || _ended)
                {
                    return new IoResult(0, _ended ? SocketError.ConnectionReset : SocketError.Success);
                }

                _waiting = true;
                answered = _answered.Arm();
            }

            _ = await answered;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer)
    {
        IoResult ready = await WaitForDataAsync();
        return ready.Ok ? new IoResult(Fill(buffer.Span), SocketError.Success) : ready;
    }

    public override ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data)
    {
        int answers = 0;
        for (ReadOnlySpan<byte> rest = data.Span; !rest.IsEmpty;)
        {
            Http2FrameHeader frame = Http2FrameHeader.Read(rest);
            answers += frame.Type is Http2FrameType.Data or Http2FrameType.Headers && frame.Has(Http2Flags.EndStream) ? 1 : 0;
            rest = rest[(Http2FrameHeader.Size + frame.Length)..];
        }

        lock (_gate)
        {
            _answers += answers;
            if (_waiting && _answers == _sent)
            {
                _waiting = false;
                _answered.Set(true);
            }
        }

        return new ValueTask<IoResult>(new IoResult(data.Length, SocketError.Success));
    }

    public override ValueTask ShutdownSendAsync() => default;

    public override void AllowBothDirections()
    {
    }

    public override bool IsReadable(out bool ended) => ended = false;

    public override void Close() => Abort();

    public override void Abort()
    {
        lock (_gate)
        {
            _ended = true;
            if (_waiting)
            {
                _waiting = false;
                _answered.Set(false);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
    }

    private int Fill(Span<byte> buffer)
    {
        if (!_started)
        {
            _started = true;
            Http2Defaults.Preface.CopyTo(buffer);
            new Http2FrameHeader(0, Http2FrameType.Settings, 0, 0).Write(buffer[Http2Defaults.Preface.Length..]);

            // Room for all answers at once.
            int start = Http2Defaults.Preface.Length + Http2FrameHeader.Size;
            new Http2FrameHeader(4, Http2FrameType.WindowUpdate, 0, 0).Write(buffer[start..]);
            BinaryPrimitives.WriteInt32BigEndian(buffer[(start + Http2FrameHeader.Size)..], 1 << 30);
            return start + Http2FrameHeader.Size + 4;
        }

        if (_before == 0 && _sent >= _from)
        {
            _before = GC.GetTotalAllocatedBytes(precise: true);
        }
        else if (_sent >= _to)
        {
            Allocated.TrySetResult(GC.GetTotalAllocatedBytes(precise: true) - _before);
            Abort();
            return 0;
        }

        int length = 0;
        lock (_gate)
        {
            for (int i = 0; i < _streams && buffer.Length - length >= Http2FrameHeader.Size + _block.Length; i++)
            {
                new Http2FrameHeader(_block.Length, Http2FrameType.Headers, Http2Flags.EndHeaders | Http2Flags.EndStream, 2 * _sent++ + 1).Write(buffer[length..]);
                _block.CopyTo(buffer[(length + Http2FrameHeader.Size)..]);
                length += Http2FrameHeader.Size + _block.Length;
            }

            if (length == 0)
            {
                throw new InvalidOperationException("The buffer is too small for a request.");
            }
        }

        return length;
    }
}
