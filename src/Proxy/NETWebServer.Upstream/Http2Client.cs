using System.Buffers.Binary;
using System.Text;
using NETWebServer.Core;
using NETWebServer.Net;
using NETWebServer.Net.Tls;
using NETWebServer.Platform;
using NETWebServer.Protocols.Http1;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Upstream;

/// <summary>
/// Speaks HTTP/2 with a server. It takes requests and gives back responses in the form of HTTP/1.1,
/// so that nothing above it needs to know. One request at a time uses the connection.
/// </summary>
/// <remarks>
/// One flow reads for as long as the connection lives. That way it answers questions of the server
/// and notices its goodbye while no request is in progress. The flow frees the connection at its end.
/// </remarks>
public sealed class Http2Client : Translator
{
    /// <summary>Makes one for a new connection.</summary>
    public static readonly Func<Transport, BufferPool, Translator> Wrap = static (transport, buffers) => new Http2Client(transport, buffers);

    /// <summary>How much of a response may wait here for a slow client.</summary>
    private const int Window = 64 * 1024;

    /// <summary>For the headers of a response together, and the same again for its trailers.</summary>
    private const int MaxHeadBytes = 32 * 1024;

    private const int MaxHeaders = 200;
    private const int MaxContinuations = 16;

    /// <summary>A server that sends so many frames without a purpose in one minute is broken.</summary>
    private const int MaxIdleFrames = 10_000;

    private const int MaxControlBytes = 8 * 1024;

    private readonly Lock _gate = new();
    private readonly BufferPool _buffers;
    private readonly bool _isSecure;
    private readonly HpackDecoder _decoder = new();
    private readonly Signal _written = new();
    private readonly Signal _readable = new();
    private readonly ReceivedData _data = new();

    // --- What is received ---
    private BufferLease _input;
    private int _start;
    private int _end;
    private BufferLease _block;
    private int _blockLength;
    private int _blockStream;
    private bool _blockEnds;
    private int _continuations;
    private int _idleFrames;
    private long _idleFramesSince = Environment.TickCount64;
    private bool _haveSettings;
    private int _receiveWindow = Http2Defaults.WindowSize;
    private int _unacknowledged;
    private int _streamWindow;
    private int _streamUnacknowledged;

    // --- The current stream ---
    private int _stream = -1;
    private bool _haveHead;
    private bool _remoteEnded;
    private bool _localEnded = true;

    // Set if the server did not want the rest of the request, so that our side of the stream never ended.
    private bool _sendCut;
    private bool _streamFailed;
    private bool _isChunked;
    private long _expected;
    private byte[] _text = [];
    private int _textStart;
    private int _chunkRemaining;
    private bool _chunkOpen;
    private bool _allGiven;

    // --- The connection ---
    private bool _broken;
    private bool _sendBroken;
    private bool _goingAway;
    private bool _disposed;
    private bool _readerEnded = true;

    // --- What is sent ---
    private byte[] _control = new byte[128];
    private int _controlLength;
    private bool _pumping;
    private BufferLease _head;
    private int _headLength;
    private bool _headPending;
    private ReadOnlyMemory<byte> _pending;
    private bool _endPending;
    private bool _isWaiting;
    private long _sendWindow = Http2Defaults.WindowSize;
    private long _streamSendWindow;
    private int _initialWindow = Http2Defaults.WindowSize;
    private bool _clearTable;

    // --- The request in the form of HTTP/1.1 ---
    private long _bodyRemaining;
    private bool _bodyChunked;
    private ChunkedDecoder _chunks;

    public Http2Client(Transport inner, BufferPool buffers)
        : base(inner)
    {
        _buffers = buffers;
        _isSecure = inner is TlsClientTransport;
    }

    public override string? Start()
    {
        if (Inner is TlsClientTransport { IsHttp2: false })
        {
            return "it does not speak HTTP/2 over TLS";
        }

        Inner.AllowBothDirections();
        _readerEnded = false;
        _control = [.. Http2Defaults.Preface];
        _controlLength = _control.Length;
        Span<byte> settings = QueueControl(12, Http2FrameType.Settings, Http2Flags.None, 0);
        WriteSetting(settings, Http2Setting.EnablePush, 0);
        WriteSetting(settings[6..], Http2Setting.InitialWindowSize, Window);
        _ = ReadAsync();
        return null;
    }

    public override bool IsCgi => false;

    public override bool CanReuse
    {
        get
        {
            lock (_gate)
            {
                // The end of the stream may still come, in a frame of its own. It is ignored then.
                return !_broken && !_sendBroken && !_goingAway && !_streamFailed && !_sendCut && _localEnded && _haveHead && _data.Length == 0 && !_isWaiting
                    && _stream < int.MaxValue - 4;
            }
        }
    }

    public override bool HasFullAnswer
    {
        get
        {
            lock (_gate)
            {
                return _remoteEnded;
            }
        }
    }

    public override bool WasRefused { get; protected set; }

    public override ReadOnlySpan<byte> Trailers => _trailers;

    private byte[] _trailers = [];

    // --- For the connection above ---

    /// <summary>Whether the connection has ended. Everything else that arrives is handled here.</summary>
    public override bool IsReadable(out bool ended)
    {
        lock (_gate)
        {
            ended = _broken || _goingAway;
            return ended;
        }
    }

    public override void AllowBothDirections()
    {
        // Already the case.
    }

    /// <summary>Takes part of a request. The first part must contain the whole head.</summary>
    public override async ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data)
    {
        int length = data.Length;
        if (_localEnded)
        {
            int end = data.Span.IndexOf("\r\n\r\n"u8);
            if (end < 0 || !TryBegin(data.Span[..(end + 2)]))
            {
                return Failed;
            }

            data = data[(end + 4)..];
            _chunks = new ChunkedDecoder();
            bool hasBody = _bodyChunked || _bodyRemaining > 0;
            if (!hasBody || data.IsEmpty)
            {
                return await SubmitAsync(default, end: !hasBody, wait: !hasBody).ConfigureAwait(false) ? new IoResult(length, default) : Failed;
            }
        }

        if (!_bodyChunked)
        {
            _bodyRemaining -= data.Length;
            return await SubmitAsync(data, end: _bodyRemaining <= 0).ConfigureAwait(false) ? new IoResult(length, default) : Failed;
        }

        while (!data.IsEmpty)
        {
            ChunkStatus status = _chunks.Read(data.Span, out int consumed, out Range range);
            ReadOnlyMemory<byte> part = status == ChunkStatus.Data ? data[range] : default;
            data = data[consumed..];
            bool done = status == ChunkStatus.Done;
            if (status == ChunkStatus.Error || ((done || !part.IsEmpty) && !await SubmitAsync(part, done).ConfigureAwait(false)))
            {
                return Failed;
            }

            if (consumed == 0)
            {
                break;
            }
        }

        return new IoResult(length, default);
    }

    /// <summary>Gives back the response as text of HTTP/1.1.</summary>
    public override async ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer)
    {
        while (true)
        {
            ValueTask<bool> readable;
            int count;
            lock (_gate)
            {
                // After the end of the connection the buffer may belong to somebody else already.
                count = _disposed ? 0 : Give(buffer.Span);
                if (count == 0 && (_allGiven || _broken || _streamFailed || (_remoteEnded && _textStart == _text.Length && _data.Length == 0)))
                {
                    return _allGiven || (_remoteEnded && !_streamFailed) ? default : Failed;
                }

                readable = count > 0 ? default : _readable.Arm();
            }

            if (count > 0)
            {
                StartPump();
                return new IoResult(count, default);
            }

            _ = await readable.ConfigureAwait(false);
        }
    }

    public override ValueTask<IoResult> WaitForDataAsync() => new(default(IoResult));

    public override ValueTask ShutdownSendAsync() => default;

    public override void Close() => Abort();

    public override void Abort()
    {
        Inner.Abort();
        lock (_gate)
        {
            Break();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (!disposing)
        {
            return;
        }

        bool last;
        lock (_gate)
        {
            _disposed = true;
            Break();
            last = _readerEnded && !_pumping;
        }

        // Ends the flows that still use the connection. The last of them frees it.
        Inner.Abort();
        if (last)
        {
            Free();
        }
    }

    private void Free()
    {
        _input.Return();
        _input = default;
        _block.Return();
        _block = default;
        _head.Return();
        _head = default;
        _data.Clear();
        Inner.Dispose();
    }

    private bool _freed;

    /// <summary>Called by each flow at its end, inside the lock.</summary>
    private bool MustFree()
    {
        if (!_disposed || !_readerEnded || _pumping || _freed)
        {
            return false;
        }

        _freed = true;
        return true;
    }

    private void Break()
    {
        _broken = true;
        _pending = default;
        _headPending = false;
        _endPending = false;
        _isWaiting = false;
        _written.Set(false);
        _readable.Set(false);
    }

    // --- Requests ---

    /// <summary>Starts a stream with a head that the proxy wrote, so its form is known.</summary>
    private bool TryBegin(ReadOnlySpan<byte> head)
    {
        lock (_gate)
        {
            if (_broken || _goingAway)
            {
                WasRefused = _goingAway && !_broken;
                return false;
            }

            _stream += 2;
            _data.Clear();
            _haveHead = false;
            _remoteEnded = false;
            _localEnded = false;
            _sendCut = false;
            _streamFailed = false;
            _isChunked = false;
            _text = [];
            _textStart = 0;
            _chunkRemaining = 0;
            _chunkOpen = false;
            _allGiven = false;
            _trailers = [];
            WasRefused = false;
            _streamWindow = Window;
            _streamUnacknowledged = 0;
            _streamSendWindow = _initialWindow;
            _bodyRemaining = 0;
            _bodyChunked = false;
            if (_head.IsEmpty && !_buffers.TryRent(BufferSize.Large, out _head))
            {
                Problem = "the memory budget is used up";
                return false;
            }

            var writer = new ByteWriter(_head.Span);
            if (_clearTable)
            {
                writer.Append(0x20);
                _clearTable = false;
            }

            Translate(ref writer, head);
            if (writer.Truncated)
            {
                Problem = "the request head is too large";
                return false;
            }

            _headLength = writer.Length;
            _headPending = true;
            return true;
        }
    }

    private void Translate(ref ByteWriter writer, ReadOnlySpan<byte> head)
    {
        int end = head.IndexOf("\r\n"u8);
        ReadOnlySpan<byte> line = head[..end];
        ReadOnlySpan<byte> rest = head[(end + 2)..];
        int first = line.IndexOf((byte)' ');
        int last = line.LastIndexOf((byte)' ');
        HpackEncoder.Write(ref writer, ":method"u8, line[..first]);
        HpackEncoder.Write(ref writer, ":scheme"u8, _isSecure ? "https"u8 : "http"u8);
        HpackEncoder.Write(ref writer, ":path"u8, line[(first + 1)..last]);

        // The pseudo headers must come first, so the host is looked for before the others are written.
        foreach (bool isHost in (ReadOnlySpan<bool>)[true, false])
        {
            for (ReadOnlySpan<byte> lines = rest; !lines.IsEmpty;)
            {
                end = lines.IndexOf("\r\n"u8);
                line = lines[..end];
                lines = lines[(end + 2)..];
                int colon = line.IndexOf((byte)':');
                ReadOnlySpan<byte> name = line[..colon];
                ReadOnlySpan<byte> value = HttpSyntax.TrimWhitespace(line[(colon + 1)..]);
                KnownHeader known = KnownHeaders.Find(name);
                if (known == KnownHeader.Host || isHost)
                {
                    if (known == KnownHeader.Host && isHost)
                    {
                        HpackEncoder.Write(ref writer, ":authority"u8, value);
                    }

                    continue;
                }

                switch (known)
                {
                    case KnownHeader.TransferEncoding:
                        _bodyChunked = true;
                        break;
                    case KnownHeader.Connection or KnownHeader.Upgrade:
                        break;
                    case KnownHeader.ContentLength:
                        _ = HttpSyntax.TryParseLength(value, out _bodyRemaining);
                        HpackEncoder.Write(ref writer, name, value);
                        break;
                    default:
                        HpackEncoder.Write(ref writer, name, value, isSecret: known is KnownHeader.Authorization or KnownHeader.Cookie);
                        break;
                }
            }
        }
    }

    /// <summary>Queues data and waits until it is copied. Returns false if the server does not take it.</summary>
    private async ValueTask<bool> SubmitAsync(ReadOnlyMemory<byte> data, bool end, bool wait = true)
    {
        ValueTask<bool> written = default;
        lock (_gate)
        {
            if (_broken || _sendBroken || _streamFailed || _remoteEnded)
            {
                _sendCut = true;
                _headPending = false;
                return false;
            }

            _pending = data;
            _endPending = end;
            _localEnded = end;
            if (wait)
            {
                _isWaiting = true;
                written = _written.Arm();
            }
        }

        StartPump();
        return !wait || await written.ConfigureAwait(false);
    }

    // --- Sending ---

    private bool HasWork => _controlLength > 0 || _headPending
        || (_pending.IsEmpty ? _endPending : _streamSendWindow > 0 && _sendWindow > 0);

    private void StartPump()
    {
        lock (_gate)
        {
            if (_pumping || _broken || _sendBroken || !HasWork)
            {
                return;
            }

            _pumping = true;
        }

        _ = PumpAsync();
    }

    private async Task PumpAsync()
    {
        BufferLease output = default;
        bool free = false;
        try
        {
            bool ok = _buffers.TryRent(BufferSize.Large, out output);
            while (true)
            {
                int length;
                lock (_gate)
                {
                    length = ok && !_broken ? Fill(output.Span) : 0;
                    if (length == 0)
                    {
                        _pumping = false;
                        if (!ok)
                        {
                            Problem = "the memory budget is used up";
                            Break();
                        }

                        free = MustFree();
                        break;
                    }
                }

                ReadOnlyMemory<byte> data = output.Memory[..length];
                while (ok && !data.IsEmpty)
                {
                    IoResult result = await Inner.SendAsync(data).ConfigureAwait(false);
                    ok = result.Ok && result.Bytes > 0;
                    data = data[Math.Max(result.Bytes, 0)..];
                }

                if (!ok)
                {
                    // What was received before may still explain it, so the reader goes on to the end.
                    lock (_gate)
                    {
                        _pumping = false;
                        _sendBroken = true;
                        StopSending();
                        free = MustFree();
                    }

                    break;
                }
            }
        }
        finally
        {
            output.Return();
        }

        if (free)
        {
            Free();
        }
    }

    private int Fill(Span<byte> output)
    {
        int length = _controlLength;
        _control.AsSpan(0, length).CopyTo(output);
        _controlLength = 0;
        if (_headPending)
        {
            // It may need two frames, and at most 18 bytes for their headers.
            if (_headLength + (2 * Http2FrameHeader.Size) > output.Length - length)
            {
                if (length > 0)
                {
                    return length;
                }

                Problem = "the request head is too large";
                Break();
                return 0;
            }

            bool ends = _pending.IsEmpty && _endPending;
            int first = Math.Min(_headLength, Http2Defaults.MaxFrameSize);
            bool single = first == _headLength;
            Http2Flags flags = (ends ? Http2Flags.EndStream : 0) | (single ? Http2Flags.EndHeaders : 0);
            new Http2FrameHeader(first, Http2FrameType.Headers, flags, _stream).Write(output[length..]);
            length += Http2FrameHeader.Size;
            _head.Span[..first].CopyTo(output[length..]);
            length += first;
            if (!single)
            {
                new Http2FrameHeader(_headLength - first, Http2FrameType.Continuation, Http2Flags.EndHeaders, _stream).Write(output[length..]);
                length += Http2FrameHeader.Size;
                _head.Span[first.._headLength].CopyTo(output[length..]);
                length += _headLength - first;
            }

            _headPending = false;
            _head.Return();
            _head = default;
            _endPending &= !ends;
        }

        while (!_pending.IsEmpty || _endPending)
        {
            int room = output.Length - length - Http2FrameHeader.Size;
            int count = (int)Math.Min(Math.Min(Math.Min(_pending.Length, Http2Defaults.MaxFrameSize), room), Math.Max(Math.Min(_sendWindow, _streamSendWindow), 0));
            if (room < 0 || (count == 0 && !_pending.IsEmpty) || (count == room && count < _pending.Length && room < 1024))
            {
                break;
            }

            bool last = count == _pending.Length && _endPending;
            new Http2FrameHeader(count, Http2FrameType.Data, last ? Http2Flags.EndStream : 0, _stream).Write(output[length..]);
            length += Http2FrameHeader.Size;
            _pending.Span[..count].CopyTo(output[length..]);
            length += count;
            _pending = _pending[count..];
            _sendWindow -= count;
            _streamSendWindow -= count;
            _endPending &= !last;
        }

        if (_isWaiting && _pending.IsEmpty && !_endPending)
        {
            _isWaiting = false;
            _written.Set(true);
        }

        return length;
    }

    private Span<byte> QueueControl(int payload, Http2FrameType type, Http2Flags flags, int stream)
    {
        int needed = _controlLength + Http2FrameHeader.Size + payload;
        if (needed > _control.Length)
        {
            Array.Resize(ref _control, Math.Max(needed, _control.Length * 2));
        }

        new Http2FrameHeader(payload, type, flags, stream).Write(_control.AsSpan(_controlLength));
        Span<byte> result = _control.AsSpan(_controlLength + Http2FrameHeader.Size, payload);
        _controlLength = needed;
        return result;
    }

    private static void WriteSetting(Span<byte> destination, Http2Setting setting, int value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(destination, (ushort)setting);
        BinaryPrimitives.WriteInt32BigEndian(destination[2..], value);
    }

    private void QueueWindowUpdate(int stream, int bytes) =>
        BinaryPrimitives.WriteInt32BigEndian(QueueControl(4, Http2FrameType.WindowUpdate, Http2Flags.None, stream), bytes);

    // --- Giving the response to the connection above ---

    private int Give(Span<byte> destination)
    {
        int total = 0;
        Span<byte> size = stackalloc byte[12];
        while (!destination.IsEmpty)
        {
            int count;
            if (_textStart < _text.Length)
            {
                count = Math.Min(_text.Length - _textStart, destination.Length);
                _text.AsSpan(_textStart, count).CopyTo(destination);
                _textStart += count;
            }
            else if (_data.Length > 0 && !_isChunked)
            {
                count = TakeData(destination);
            }
            else if (_chunkRemaining > 0)
            {
                count = TakeData(destination[..Math.Min(destination.Length, _chunkRemaining)]);
                _chunkRemaining -= count;
            }
            else if (_chunkOpen)
            {
                SetText("\r\n"u8);
                _chunkOpen = false;
                continue;
            }
            else if (_data.Length > 0)
            {
                _chunkRemaining = _data.Length;
                _chunkOpen = true;
                var writer = new ByteWriter(size);
                writer.AppendFormatted(_chunkRemaining, "x");
                writer.Append("\r\n"u8);
                SetText(writer.Written);
                continue;
            }
            else if (_isChunked && _remoteEnded && !_allGiven && !_streamFailed)
            {
                SetText("0\r\n\r\n"u8);
                _allGiven = true;
                continue;
            }
            else
            {
                break;
            }

            total += count;
            destination = destination[count..];
        }

        return total;
    }

    private void SetText(ReadOnlySpan<byte> text)
    {
        _text = text.ToArray();
        _textStart = 0;
    }

    private int TakeData(Span<byte> destination)
    {
        int count = _data.Read(destination);
        GiveCredit(count);
        _streamUnacknowledged += count;
        if (_streamUnacknowledged >= Window / 2 && !_remoteEnded)
        {
            QueueWindowUpdate(_stream, _streamUnacknowledged);
            _streamWindow += _streamUnacknowledged;
            _streamUnacknowledged = 0;
        }

        return count;
    }

    private void GiveCredit(int bytes)
    {
        _unacknowledged += bytes;
        if (_unacknowledged >= Http2Defaults.WindowSize / 2)
        {
            QueueWindowUpdate(0, _unacknowledged);
            _receiveWindow += _unacknowledged;
            _unacknowledged = 0;
        }
    }

    // --- Receiving ---

    private async Task ReadAsync()
    {
        try
        {
            StartPump();
            while (true)
            {
                if (_start == _end)
                {
                    // Hold no memory while the server is silent.
                    _start = _end = 0;
                    _input.Return();
                    _input = default;
                    if (await Inner.WaitForDataAsync().ConfigureAwait(false) is { Ok: false })
                    {
                        break;
                    }
                }

                if (!MakeRoom())
                {
                    Problem ??= "the memory budget is used up";
                    break;
                }

                IoResult result = await Inner.ReceiveAsync(_input.Memory[_end..]).ConfigureAwait(false);
                if (!result.Ok || result.Bytes == 0)
                {
                    break;
                }

                _end += result.Bytes;
                string? problem;
                lock (_gate)
                {
                    if (Environment.TickCount64 - _idleFramesSince > 60_000)
                    {
                        _idleFramesSince = Environment.TickCount64;
                        _idleFrames = 0;
                    }

                    problem = Process();
                    if (problem is null && (_idleFrames > MaxIdleFrames || _controlLength > MaxControlBytes))
                    {
                        problem = "it sent too many frames without a purpose";
                    }
                }

                if (problem is not null)
                {
                    Problem ??= problem;
                    break;
                }

                StartPump();
            }
        }
        catch (Exception e)
        {
            // Whatever it is, it must cost only this connection.
            Problem ??= "an error in the HTTP/2 client: " + e.Message;
        }

        bool free;
        lock (_gate)
        {
            _readerEnded = true;

            Break();
            free = MustFree();
        }

        Inner.Abort();
        if (free)
        {
            Free();
        }
    }

    private bool MakeRoom()
    {
        int length = _end - _start;
        if (_input.IsEmpty)
        {
            return _buffers.TryRent(BufferSize.Medium, out _input);
        }

        if (_start > 0)
        {
            _input.Memory[_start.._end].CopyTo(_input.Memory);
        }
        else if (_end == _input.Length)
        {
            // Only a full frame together with its header needs more than the usual size.
            if (_input.Length == BufferPool.LargeBytes || !_buffers.TryRent(BufferSize.Large, out BufferLease larger))
            {
                return false;
            }

            _input.Memory[.._end].CopyTo(larger.Memory);
            _input.Return();
            _input = larger;
        }

        _start = 0;
        _end = length;
        return true;
    }

    /// <summary>Handles all complete frames. Returns what is wrong, or null.</summary>
    private string? Process()
    {
        while (_end - _start >= Http2FrameHeader.Size)
        {
            ReadOnlySpan<byte> input = _input.Span[_start.._end];
            Http2FrameHeader frame = Http2FrameHeader.Read(input);
            if (frame.Length > Http2Defaults.MaxFrameSize || (!_haveSettings && frame.Type != Http2FrameType.Settings))
            {
                return _haveSettings ? "it sent a frame that is too large" : "it does not speak HTTP/2";
            }

            if (input.Length < Http2FrameHeader.Size + frame.Length)
            {
                break;
            }

            if ((_blockStream != 0) != (frame.Type == Http2FrameType.Continuation) || (_blockStream != 0 && frame.StreamId != _blockStream))
            {
                return "it interrupted a header block";
            }

            _start += Http2FrameHeader.Size + frame.Length;
            if (Handle(frame, input.Slice(Http2FrameHeader.Size, frame.Length)) is { } problem)
            {
                return problem;
            }
        }

        return null;
    }

    private string? Handle(Http2FrameHeader frame, ReadOnlySpan<byte> payload)
    {
        _idleFrames++;
        switch (frame.Type)
        {
            case Http2FrameType.Data:
                return OnData(frame, payload);

            case Http2FrameType.Headers:
                if (!TryRemovePadding(frame, ref payload) || (frame.Has(Http2Flags.Priority) && payload.Length < 5))
                {
                    return "it sent an invalid HEADERS frame";
                }

                payload = frame.Has(Http2Flags.Priority) ? payload[5..] : payload;
                if (frame.StreamId == 0 || frame.StreamId > _stream || frame.StreamId % 2 == 0)
                {
                    return "it sent headers for a stream that does not exist";
                }

                _blockEnds = frame.Has(Http2Flags.EndStream);
                if (frame.Has(Http2Flags.EndHeaders))
                {
                    return OnBlock(frame.StreamId, payload);
                }

                _blockStream = frame.StreamId;
                _blockLength = 0;
                _continuations = 0;
                return KeepBlock(payload);

            case Http2FrameType.Continuation:
                if (++_continuations > MaxContinuations)
                {
                    return "it sent a header block in too many pieces";
                }

                if (KeepBlock(payload) is { } problem)
                {
                    return problem;
                }

                if (!frame.Has(Http2Flags.EndHeaders))
                {
                    return null;
                }

                int stream = _blockStream;
                _blockStream = 0;
                string? result = OnBlock(stream, _blockLength == 0 ? default : _block.Span[.._blockLength]);
                _block.Return();
                _block = default;
                return result;

            case Http2FrameType.ResetStream:
                if (payload.Length != 4 || frame.StreamId == 0 || frame.StreamId > _stream)
                {
                    return "it sent an invalid RST_STREAM frame";
                }

                if (frame.StreamId == _stream)
                {
                    OnReset((Http2Error)BinaryPrimitives.ReadInt32BigEndian(payload));
                }

                return null;

            case Http2FrameType.Settings:
                return OnSettings(frame, payload);

            case Http2FrameType.Ping:
                if (payload.Length != 8 || frame.StreamId != 0)
                {
                    return "it sent an invalid PING frame";
                }

                if (!frame.Has(Http2Flags.Ack))
                {
                    payload.CopyTo(QueueControl(8, Http2FrameType.Ping, Http2Flags.Ack, 0));
                }

                return null;

            case Http2FrameType.GoAway:
                if (payload.Length < 8 || frame.StreamId != 0)
                {
                    return "it sent an invalid GOAWAY frame";
                }

                _goingAway = true;
                if ((BinaryPrimitives.ReadInt32BigEndian(payload) & int.MaxValue) < _stream && !_remoteEnded)
                {
                    // It promises that it has not looked at this request.
                    WasRefused = !_haveHead;
                    FailStream("it is closing the connection");
                }

                return null;

            case Http2FrameType.WindowUpdate:
                return OnWindowUpdate(frame, payload);

            case Http2FrameType.PushPromise:
                return "it sent a PUSH_PROMISE frame without permission";

            default:
                return null;
        }
    }

    private static bool TryRemovePadding(Http2FrameHeader frame, ref ReadOnlySpan<byte> payload)
    {
        if (!frame.Has(Http2Flags.Padded))
        {
            return true;
        }

        if (payload.IsEmpty || payload[0] >= payload.Length)
        {
            return false;
        }

        payload = payload[1..^payload[0]];
        return true;
    }

    private string? KeepBlock(ReadOnlySpan<byte> payload)
    {
        int needed = _blockLength + payload.Length;
        if (needed > MaxHeadBytes)
        {
            return "its response headers are too large";
        }

        if (needed > _block.Length)
        {
            if (!_buffers.TryRent(BufferSize.Large, out BufferLease larger))
            {
                return "the memory budget is used up";
            }

            _block.Return();
            _block = larger;
        }

        if (!payload.IsEmpty)
        {
            payload.CopyTo(_block.Span[_blockLength..]);
        }

        _blockLength = needed;
        return null;
    }

    private string? OnData(Http2FrameHeader frame, ReadOnlySpan<byte> payload)
    {
        if (frame.StreamId == 0 || frame.StreamId > _stream)
        {
            return "it sent data for a stream that does not exist";
        }

        if (!TryRemovePadding(frame, ref payload))
        {
            return "it sent an invalid DATA frame";
        }

        if (frame.Length > _receiveWindow)
        {
            return "it sent more data than allowed";
        }

        _receiveWindow -= frame.Length;
        GiveCredit(frame.Length - payload.Length);
        if (frame.StreamId != _stream || _streamFailed)
        {
            // The rest of a response that nobody wanted to the end.
            GiveCredit(payload.Length);
            return null;
        }

        if (!_haveHead || _remoteEnded || frame.Length > _streamWindow)
        {
            return "it sent data where none is allowed";
        }

        _streamWindow -= frame.Length;
        _streamUnacknowledged += frame.Length - payload.Length;
        if (!payload.IsEmpty)
        {
            _idleFrames--;
            if (!_isChunked && (_expected -= payload.Length) < 0)
            {
                return "it sent more data than it announced";
            }

            if (!_data.TryAdd(_buffers, payload))
            {
                return "the memory budget is used up";
            }
        }

        if (frame.Has(Http2Flags.EndStream))
        {
            EndRemote();
        }

        _readable.Set(true);
        return null;
    }

    private string? OnBlock(int stream, ReadOnlySpan<byte> block)
    {
        var response = new ResponseText();
        if (!_decoder.TryDecode(block, ref response))
        {
            return "it sent a header block that cannot be decoded";
        }

        if (stream != _stream || _streamFailed)
        {
            return null;
        }

        if (_remoteEnded || (_haveHead && !_blockEnds))
        {
            return "it sent headers where none are allowed";
        }

        if (response.Finish(isTrailer: _haveHead) is { } problem)
        {
            return problem;
        }

        if (_haveHead)
        {
            _trailers = response.Headers;
        }
        else
        {
            _haveHead = response.Status >= 200;
            if (!_haveHead && _blockEnds)
            {
                return "it ended the response before the final status";
            }

            _isChunked = _haveHead && response.Length < 0 && response.Status is not (204 or 304);
            _expected = Math.Max(response.Length, 0);

            // Informational responses may come one right after another.
            byte[] head = response.ToHead(_isChunked);
            _text = _textStart < _text.Length ? [.. _text.AsSpan(_textStart), .. head] : head;
            _textStart = 0;
        }

        if (_blockEnds)
        {
            EndRemote();
        }

        _readable.Set(true);
        return null;
    }

    /// <summary>The answer is complete, so the server does not need the rest of the request.</summary>
    private void EndRemote()
    {
        _remoteEnded = true;
        StopSending();
    }

    private void OnReset(Http2Error error)
    {
        if (_remoteEnded)
        {
            return;
        }

        WasRefused = error == Http2Error.RefusedStream && !_haveHead;
        FailStream($"it ended the request with the error {error}");
    }

    private void FailStream(string reason)
    {
        Problem ??= reason;
        _streamFailed = true;
        StopSending();
        _readable.Set(false);
    }

    private void StopSending()
    {
        _sendCut |= _headPending || _endPending || !_pending.IsEmpty || !_localEnded;
        _pending = default;
        _headPending = false;
        _endPending = false;
        if (_isWaiting)
        {
            _isWaiting = false;
            _written.Set(false);
        }
    }

    private string? OnSettings(Http2FrameHeader frame, ReadOnlySpan<byte> payload)
    {
        if (frame.StreamId != 0 || payload.Length % 6 != 0 || (!_haveSettings && frame.Has(Http2Flags.Ack)))
        {
            return _haveSettings ? "it sent an invalid SETTINGS frame" : "it does not speak HTTP/2";
        }

        if (frame.Has(Http2Flags.Ack))
        {
            return null;
        }

        _haveSettings = true;
        for (; !payload.IsEmpty; payload = payload[6..])
        {
            uint value = BinaryPrimitives.ReadUInt32BigEndian(payload[2..]);
            switch ((Http2Setting)BinaryPrimitives.ReadUInt16BigEndian(payload))
            {
                case Http2Setting.InitialWindowSize when value > int.MaxValue:
                    return "it sent an invalid setting";
                case Http2Setting.InitialWindowSize:
                    _streamSendWindow += (long)value - _initialWindow;
                    _initialWindow = (int)value;
                    break;
                case Http2Setting.HeaderTableSize:
                    _clearTable |= value < Http2Defaults.HeaderTableSize;
                    break;
            }
        }

        _ = QueueControl(0, Http2FrameType.Settings, Http2Flags.Ack, 0);
        return _streamSendWindow > int.MaxValue ? "it sent an invalid setting" : null;
    }

    private string? OnWindowUpdate(Http2FrameHeader frame, ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 4)
        {
            return "it sent an invalid WINDOW_UPDATE frame";
        }

        int added = BinaryPrimitives.ReadInt32BigEndian(payload) & int.MaxValue;
        if (frame.StreamId == 0)
        {
            _sendWindow += added;
        }
        else if (frame.StreamId == _stream)
        {
            _streamSendWindow += added;
        }

        // Uploads need many of these, so they do not count as useless while something is sent.
        _idleFrames -= _localEnded ? 0 : 1;
        return added == 0 || _sendWindow > int.MaxValue || _streamSendWindow > int.MaxValue ? "it sent an invalid WINDOW_UPDATE frame" : null;
    }

    /// <summary>Turns a header block into lines of HTTP/1.1.</summary>
    private sealed class ResponseText : IHeaderSink
    {
        private readonly MemoryStream _lines = new();
        private string? _problem;
        private bool _regular;
        private int _count;

        public int Status { get; private set; }

        public long Length { get; private set; } = -1;

        public byte[] Headers => _lines.ToArray();

        public void OnHeader(scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value)
        {
            if (_problem is not null)
            {
                return;
            }

            if (name.SequenceEqual(":status"u8))
            {
                if (_regular || Status != 0 || value.Length != 3 || !HttpSyntax.TryParseLength(value, out long status) || status is < 100 or > 599 or 101)
                {
                    _problem = "it sent an invalid status";
                    return;
                }

                Status = (int)status;
                return;
            }

            _regular = true;
            if (!HttpSyntax.IsToken(name) || name.ContainsAnyInRange((byte)'A', (byte)'Z') || !HttpSyntax.IsFieldValue(value))
            {
                _problem = "it sent an invalid header";
                return;
            }

            if (++_count > MaxHeaders || _lines.Length + name.Length + value.Length + 4 > MaxHeadBytes)
            {
                _problem = "its response headers are too large";
                return;
            }

            switch (KnownHeaders.Find(name))
            {
                case KnownHeader.Connection or KnownHeader.TransferEncoding or KnownHeader.Upgrade:
                    _problem = "it sent a header that is only for HTTP/1.1";
                    return;
                case KnownHeader.ContentLength:
                    if (Length >= 0 || !HttpSyntax.TryParseLength(value, out long length))
                    {
                        _problem = "it sent an invalid Content-Length header";
                        return;
                    }

                    Length = length;
                    break;
            }

            _lines.Write(name);
            _lines.Write(": "u8);
            _lines.Write(value);
            _lines.Write("\r\n"u8);
        }

        public string? Finish(bool isTrailer) =>
            _problem ?? (isTrailer == (Status != 0) ? "it sent an invalid header block" : null);

        public byte[] ToHead(bool chunked)
        {
            byte[] start = Encoding.ASCII.GetBytes(chunked ? $"HTTP/1.1 {Status} \r\nTransfer-Encoding: chunked\r\n" : $"HTTP/1.1 {Status} \r\n");
            return [.. start, .. Headers, .. "\r\n"u8];
        }
    }
}
