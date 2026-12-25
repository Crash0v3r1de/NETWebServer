using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Protocols.Http1;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Http.Server;

/// <content>Receiving. Everything here runs on the connection's own flow, except reading a request body.</content>
internal sealed partial class Http2Session
{
    // Attacks on HTTP/2 use frames that cost the client nothing and the server something. A
    // connection has a number of points for them, which come back with time and with real work.
    private const int MaxPoints = 1000;
    private const int PointsPerSecond = 100;
    private const int FramePrice = 1;

    /// <summary>For a stream that ends early, whoever ended it. That allows 100 at once and 10 each second.</summary>
    private const int ResetPrice = 10;

    /// <summary>A header block may come in this many pieces.</summary>
    private const int MaxContinuations = 16;

    /// <summary>For how many streams that were reset late frames are ignored.</summary>
    private const int RememberedStreams = 256;

    /// <summary>After a fault, so much is still read and dropped, so that the client can learn the reason.</summary>
    private const long MaxDropped = 1024 * 1024;

    private BufferLease _input;
    private int _start;
    private int _end;

    // The DATA frame that is being received.
    private Http2Exchange? _dataStream;
    private int _dataRemaining;
    private int _paddingRemaining;
    private bool _dataEnds;

    // The header block that is being received in several frames.
    private BufferLease _block;
    private int _blockLength;
    private int _blockStream;
    private bool _blockEnds;
    private int _continuations;

    private int _receiveWindow = ConnectionWindow;
    private int _unacknowledged;
    private int[] _remembered = [];
    private int _nextRemembered;
    private int _points = MaxPoints;
    private long _pointsAt = Environment.TickCount64;
    private bool _isFlooded;
    private bool _haveSettings;
    private long _dropped;

    private async Task ReadAsync()
    {
        while (true)
        {
            int needed = ProcessInput();
            if (_isFlooded && !_failed)
            {
                Fail(Http2Error.EnhanceYourCalm, "too many frames without a purpose");
            }

            StartPump();
            if (_failed)
            {
                _start = _end = 0;
                needed = 1;
            }

            if (_start == _end)
            {
                _start = _end = 0;
                if (IsQuiet)
                {
                    // Hold no memory while nothing happens.
                    _input.Return();
                    _input = default;
                    if (await _transport.WaitForDataAsync().ConfigureAwait(false) is { Ok: false })
                    {
                        return;
                    }
                }
            }

            if (!MakeRoom(needed))
            {
                _endpoint.Log.Write(LogLevel.Error, LogEvent.ConnectionRefusedMemory, "the memory budget is used up; closing a connection");
                return;
            }

            IoResult received = await _transport.ReceiveAsync(_input.Memory[_end..]).ConfigureAwait(false);
            if (!received.Ok || received.Bytes == 0)
            {
                return;
            }

            _end += received.Bytes;
            _dropped += _failed ? received.Bytes : 0;
            if (_dropped > MaxDropped)
            {
                return;
            }
        }
    }

    /// <summary>Whether no request is in progress.</summary>
    private bool IsQuiet
    {
        get
        {
            lock (_gate)
            {
                return _running == 0;
            }
        }
    }

    /// <summary>Makes sure that so many bytes from the start on fit, and that something can be received.</summary>
    private bool MakeRoom(int needed)
    {
        if (_input.Length - _start >= needed && _end < _input.Length)
        {
            return true;
        }

        int length = _end - _start;
        if (_input.Length >= needed && length < _input.Length)
        {
            _input.Memory[_start.._end].CopyTo(_input.Memory);
        }
        else
        {
            BufferSize size = needed <= BufferPool.SmallBytes ? BufferSize.Small : needed <= BufferPool.MediumBytes ? BufferSize.Medium : BufferSize.Large;
            if (!_endpoint.Buffers.TryRent(size, out BufferLease larger))
            {
                return false;
            }

            if (length > 0)
            {
                _input.Memory[_start.._end].CopyTo(larger.Memory);
            }

            _input.Return();
            _input = larger;
        }

        _start = 0;
        _end = length;
        return true;
    }

    /// <summary>Handles all complete frames. Returns how many bytes the next step needs at once.</summary>
    private int ProcessInput()
    {
        while (!_failed && !_isFlooded)
        {
            ReadOnlySpan<byte> input = _end == 0 ? default : _input.Span[_start.._end];
            if (_dataRemaining + _paddingRemaining > 0)
            {
                if (input.IsEmpty)
                {
                    // A larger buffer needs fewer operations for a large body.
                    return _dataRemaining > BufferPool.SmallBytes ? BufferPool.MediumBytes : 1;
                }

                OnDataBytes(input);
                continue;
            }

            if (input.Length < Http2FrameHeader.Size)
            {
                return Http2FrameHeader.Size;
            }

            Http2FrameHeader frame = Http2FrameHeader.Read(input);
            if (!IsAllowedHere(frame))
            {
                return 1;
            }

            // Data is handled as it comes, other frames in one piece.
            int needed = Http2FrameHeader.Size + (frame.Type == Http2FrameType.Data ? (frame.Has(Http2Flags.Padded) ? 1 : 0) : frame.Length);
            if (input.Length < needed)
            {
                WatchHeaders(frame.Type == Http2FrameType.Headers || _blockStream != 0);
                return needed;
            }

            _start += needed;
            ReadOnlySpan<byte> payload = input[Http2FrameHeader.Size..needed];
            switch (frame.Type)
            {
                case Http2FrameType.Data:
                    OnData(frame, payload);
                    break;
                case Http2FrameType.Headers:
                    OnHeaders(frame, payload);
                    break;
                case Http2FrameType.Continuation:
                    OnContinuation(frame, payload);
                    break;
                case Http2FrameType.Priority:
                    OnPriority(frame, payload);
                    break;
                case Http2FrameType.PriorityUpdate:
                    OnPriorityUpdate(frame, payload);
                    break;
                case Http2FrameType.ResetStream:
                    OnReset(frame, payload);
                    break;
                case Http2FrameType.Settings:
                    OnSettings(frame, payload);
                    break;
                case Http2FrameType.Ping:
                    OnPing(frame, payload);
                    break;
                case Http2FrameType.WindowUpdate:
                    OnWindowUpdate(frame, payload);
                    break;
                case Http2FrameType.GoAway:
                    OnGoAway(frame);
                    break;
                case Http2FrameType.PushPromise:
                    Fail(Http2Error.Protocol, "a client cannot push");
                    break;
                default:
                    Spend(FramePrice);
                    break;
            }
        }

        return 1;
    }

    /// <summary>Checks what can be known from the frame header, before anything of the frame is stored.</summary>
    private bool IsAllowedHere(Http2FrameHeader frame)
    {
        if (frame.Length > Http2Defaults.MaxFrameSize)
        {
            Fail(Http2Error.FrameSize, "a frame is too large");
        }
        else if (frame is { Type: Http2FrameType.Data, Length: 0 } && frame.Has(Http2Flags.Padded))
        {
            Fail(Http2Error.FrameSize, "a frame is too short");
        }
        else if (!_haveSettings && (frame.Type != Http2FrameType.Settings || frame.Has(Http2Flags.Ack)))
        {
            Fail(Http2Error.Protocol, "the first frame is not SETTINGS");
        }
        else if (_blockStream != 0 && (frame.Type != Http2FrameType.Continuation || frame.StreamId != _blockStream))
        {
            Fail(Http2Error.Protocol, "a header block was interrupted");
        }
        else if (_blockStream == 0 && frame.Type == Http2FrameType.Continuation)
        {
            Fail(Http2Error.Protocol, "a CONTINUATION frame continues nothing");
        }

        return !_failed;
    }

    // --- Protection against floods ---

    private void Spend(int points)
    {
        lock (_gate)
        {
            SpendLocked(points);
        }
    }

    private void SpendLocked(int points)
    {
        long now = Now;
        long earned = (now - _pointsAt) * PointsPerSecond / 1000;
        if (earned > 0)
        {
            _points = (int)Math.Min(MaxPoints, _points + earned);
            _pointsAt = now;
        }

        _points -= points;
        _isFlooded |= _points < 0;
    }

    private void AddCredit(int points) => _points = Math.Min(MaxPoints, _points + points);

    private void Remember(int streamId)
    {
        SpendLocked(ResetPrice);
        if (_remembered.Length == 0)
        {
            _remembered = new int[RememberedStreams];
        }

        _remembered[_nextRemembered] = streamId;
        _nextRemembered = (_nextRemembered + 1) % RememberedStreams;
    }

    /// <summary>One deadline for a whole header block. Sending single bytes does not move it.</summary>
    private void WatchHeaders(bool waiting)
    {
        lock (_gate)
        {
            if (!waiting)
            {
                _headDeadline = Never;
            }
            else if (_headDeadline == Never)
            {
                _headDeadline = Now + Server.HeaderTimeoutMs;
                ArmTimer(_headDeadline);
            }
        }
    }

    // --- Header blocks ---

    private void OnHeaders(Http2FrameHeader frame, ReadOnlySpan<byte> payload)
    {
        if (!TryRemovePadding(frame, ref payload))
        {
            return;
        }

        if (frame.Has(Http2Flags.Priority))
        {
            if (payload.Length < 5)
            {
                Fail(Http2Error.FrameSize, "a HEADERS frame is too short");
                return;
            }

            if ((BinaryPrimitives.ReadInt32BigEndian(payload) & int.MaxValue) == frame.StreamId)
            {
                Fail(Http2Error.Protocol, "a stream depends on itself");
                return;
            }

            payload = payload[5..];
        }

        if (frame.StreamId % 2 == 0)
        {
            Fail(Http2Error.Protocol, "a HEADERS frame has an invalid stream number");
            return;
        }

        bool ends = frame.Has(Http2Flags.EndStream);
        if (frame.Has(Http2Flags.EndHeaders))
        {
            WatchHeaders(false);
            OnBlock(frame.StreamId, ends, payload);
            return;
        }

        _blockStream = frame.StreamId;
        _blockEnds = ends;
        _continuations = 0;
        _blockLength = 0;
        KeepBlock(payload);
        WatchHeaders(true);
    }

    private void OnContinuation(Http2FrameHeader frame, ReadOnlySpan<byte> payload)
    {
        if (++_continuations > MaxContinuations)
        {
            Fail(Http2Error.EnhanceYourCalm, "a header block has too many pieces");
            return;
        }

        if (!KeepBlock(payload) || !frame.Has(Http2Flags.EndHeaders))
        {
            return;
        }

        WatchHeaders(false);
        int stream = _blockStream;
        _blockStream = 0;
        OnBlock(stream, _blockEnds, _blockLength == 0 ? default : _block.Span[.._blockLength]);
        _block.Return();
        _block = default;
    }

    private bool KeepBlock(ReadOnlySpan<byte> payload)
    {
        int needed = _blockLength + payload.Length;
        if (needed > Server.MaxHeadBytes)
        {
            Fail(Http2Error.EnhanceYourCalm, "a header block is too large");
            return false;
        }

        if (needed > _block.Length)
        {
            if (!_endpoint.Buffers.TryRent(needed <= BufferPool.MediumBytes ? BufferSize.Medium : BufferSize.Large, out BufferLease larger))
            {
                Fail(Http2Error.Internal, "the memory budget is used up");
                return false;
            }

            if (_blockLength > 0)
            {
                _block.Span[.._blockLength].CopyTo(larger.Span);
            }

            _block.Return();
            _block = larger;
        }

        if (!payload.IsEmpty)
        {
            payload.CopyTo(_block.Span[_blockLength..]);
        }

        _blockLength = needed;
        return true;
    }

    /// <summary>Decodes a complete block, even if the request is refused, because later blocks may refer to it.</summary>
    private void OnBlock(int streamId, bool ends, ReadOnlySpan<byte> block)
    {
        if (streamId <= _lastStream)
        {
            OnTrailers(streamId, ends, block);
            return;
        }

        _lastStream = streamId;
        bool accepted;
        bool refused;
        lock (_gate)
        {
            // After GOAWAY the client knows that it must repeat this request elsewhere.
            refused = !_closing && _running >= _maxStreams;
            accepted = !_closing && !refused;
        }

        if (!accepted)
        {
            if (!DecodeUnused(block))
            {
                return;
            }

            if (refused)
            {
                lock (_gate)
                {
                    Remember(streamId);
                    QueueReset(streamId, Http2Error.RefusedStream);
                }
            }

            return;
        }

        Http2Exchange exchange = _state.Http2Exchanges.Rent();
        exchange.Begin(this, _endpoint.Services, _transport, _connectionId, ++_requests, _preface);
        exchange.Server = Server;
        exchange.StreamId = streamId;
        exchange.RemoteEnded = ends;
        StreamRequestHead head = exchange.Head;
        head.Begin(_endpoint.Buffers, Server.MaxHeadBytes);
        bool decoded = _decoder.TryDecode(block, ref head);
        head.Finish();
        if (!decoded || head.Problem == HeadProblem.Malformed || (ends && head.ContentLength > 0))
        {
            string reason = head.Problem == HeadProblem.Malformed ? head.Reason : "the body is shorter than its length";
            exchange.Release();
            _state.Http2Exchanges.Return(exchange);
            if (!decoded)
            {
                Fail(Http2Error.Compression, "a header block cannot be decoded");
                return;
            }

            LogRefused(reason);
            lock (_gate)
            {
                Remember(streamId);
                QueueReset(streamId, Http2Error.Protocol);
            }

            return;
        }

        exchange.RejectStatus = head.Problem switch { HeadProblem.TooLarge => 431, HeadProblem.NoMemory => 503, _ => 0 };
        exchange.HeadDone(!ends);
        if (head.TryGet("priority"u8, out ReadOnlySpan<byte> priority))
        {
            ReadPriority(exchange, priority);
        }

        lock (_gate)
        {
            exchange.SendWindow = _initialWindow;
            _streams.Add(streamId, exchange);
            _running++;
            _idleDeadline = Never;
            if (_quietDeadline != Never)
            {
                _quietDeadline = Math.Min(Now + QuietMoment.Ms, _quietLimit);
            }

            AddCredit(1);
            if (Server.KeepAliveTimeoutMs == 0)
            {
                GoAway(Http2Error.None);
            }
            else if (_requests >= Server.KeepAliveRequests)
            {
                RetireWhenQuiet();
            }
        }

        exchange.Start();
    }

    private void OnTrailers(int streamId, bool ends, ReadOnlySpan<byte> block)
    {
        var check = new TrailerCheck();
        if (!_decoder.TryDecode(block, ref check))
        {
            Fail(Http2Error.Compression, "a header block cannot be decoded");
            return;
        }

        bool closed = false;
        lock (_gate)
        {
            if (!_streams.TryGetValue(streamId, out Http2Exchange? exchange))
            {
                closed = !IsRemembered(streamId);
            }
            else if (exchange.RemoteEnded)
            {
                Reset(exchange, Http2Error.StreamClosed);
            }
            else if (!ends || check.IsMalformed)
            {
                Reset(exchange, Http2Error.Protocol);
            }
            else
            {
                EndRemote(exchange);
            }
        }

        if (closed)
        {
            Fail(Http2Error.StreamClosed, "a HEADERS frame for a stream that has ended");
        }
    }

    private bool DecodeUnused(ReadOnlySpan<byte> block)
    {
        var unused = new TrailerCheck();
        if (_decoder.TryDecode(block, ref unused))
        {
            return true;
        }

        Fail(Http2Error.Compression, "a header block cannot be decoded");
        return false;
    }

    private void LogRefused(string reason)
    {
        if (_endpoint.Log.IsEnabled(LogLevel.Info))
        {
            _endpoint.Log.Write(LogLevel.Info, LogEvent.RequestRejected, $"client {_transport.Client} sent an invalid request: {reason}");
        }
    }

    private bool TryRemovePadding(Http2FrameHeader frame, ref ReadOnlySpan<byte> payload)
    {
        if (!frame.Has(Http2Flags.Padded))
        {
            return true;
        }

        if (payload.IsEmpty)
        {
            Fail(Http2Error.FrameSize, "a frame is too short");
            return false;
        }

        int padding = payload[0];
        if (padding >= payload.Length)
        {
            Fail(Http2Error.Protocol, "the padding is longer than its frame");
            return false;
        }

        payload = payload[1..^padding];
        return true;
    }

    /// <summary>The client may still send frames of this stream, because it did not know yet that it was reset or not accepted.</summary>
    private bool IsRemembered(int streamId) => streamId > _finalStream || Array.IndexOf(_remembered, streamId) >= 0;

    // --- Request bodies ---

    private void OnData(Http2FrameHeader frame, ReadOnlySpan<byte> start)
    {
        int padding = start.IsEmpty ? 0 : start[0];
        if (frame.StreamId == 0 || frame.StreamId > _lastStream)
        {
            Fail(Http2Error.Protocol, "a DATA frame for a stream that does not exist");
            return;
        }

        if (start.Length + padding > frame.Length)
        {
            Fail(Http2Error.Protocol, "the padding is longer than its frame");
            return;
        }

        bool closed = false;
        bool tooMuch = false;
        lock (_gate)
        {
            _dataRemaining = frame.Length - start.Length - padding;
            _paddingRemaining = padding;
            _dataEnds = frame.Has(Http2Flags.EndStream);
            _dataStream = null;
            if (_dataRemaining == 0 && !_dataEnds)
            {
                SpendLocked(FramePrice);
            }

            // Padding counts too, and dropped data as well.
            tooMuch = frame.Length > _receiveWindow;
            _receiveWindow -= frame.Length;
            GiveCredit(start.Length + padding);
            if (!_streams.TryGetValue(frame.StreamId, out Http2Exchange? exchange))
            {
                closed = !IsRemembered(frame.StreamId);
            }
            else if (exchange.RemoteEnded)
            {
                Reset(exchange, Http2Error.StreamClosed);
            }
            else if (frame.Length > exchange.ReceiveWindow)
            {
                Reset(exchange, Http2Error.FlowControl);
            }
            else
            {
                exchange.ReceiveWindow -= frame.Length;
                exchange.Unacknowledged += start.Length + padding;
                _dataStream = exchange;
                if (_dataRemaining == 0)
                {
                    DataDone();
                }
            }
        }

        if (tooMuch)
        {
            Fail(Http2Error.FlowControl, "more data than allowed");
        }
        else if (closed)
        {
            Fail(Http2Error.StreamClosed, "a DATA frame for a stream that has ended");
        }
    }

    private void OnDataBytes(ReadOnlySpan<byte> input)
    {
        int count = Math.Min(input.Length, _dataRemaining);
        if (count == 0)
        {
            int padding = Math.Min(input.Length, _paddingRemaining);
            _paddingRemaining -= padding;
            _start += padding;
            return;
        }

        _dataRemaining -= count;
        _start += count;
        lock (_gate)
        {
            // The handler may have ended the stream in the meantime.
            if (_dataStream is not { } exchange || !_streams.TryGetValue(exchange.StreamId, out Http2Exchange? open) || open != exchange)
            {
                GiveCredit(count);
                _dataStream = null;
                return;
            }

            exchange.BodyReceived += count;
            if (exchange.Head.ContentLength >= 0 && exchange.BodyReceived > exchange.Head.ContentLength)
            {
                GiveCredit(count);
                Reset(exchange, Http2Error.Protocol);
                return;
            }

            int before = exchange.Input.Length;
            if (!exchange.Input.TryAdd(_endpoint.Buffers, input[..count]))
            {
                GiveCredit(count - (exchange.Input.Length - before));
                Reset(exchange, Http2Error.Internal);
                return;
            }

            exchange.Readable.Set(true);
            if (_dataRemaining == 0)
            {
                DataDone();
            }
        }
    }

    private void DataDone()
    {
        Http2Exchange exchange = _dataStream!;
        _dataStream = null;
        if (_dataEnds)
        {
            EndRemote(exchange);
        }
    }

    private void EndRemote(Http2Exchange exchange)
    {
        exchange.RemoteEnded = true;
        if (exchange.Head.ContentLength >= 0 && exchange.BodyReceived != exchange.Head.ContentLength)
        {
            Reset(exchange, Http2Error.Protocol);
            return;
        }

        exchange.Readable.Set(true);
    }

    /// <summary>These bytes use no memory any more, so the client may send as many again.</summary>
    private void GiveCredit(int bytes)
    {
        _unacknowledged += bytes;
        if (_unacknowledged >= ConnectionWindow / 2 && !_failed && !_ended)
        {
            QueueWindowUpdate(0, _unacknowledged);
            _receiveWindow += _unacknowledged;
            _unacknowledged = 0;
        }
    }

    /// <summary>Reads part of a request body for its handler. Zero means the end.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<int> ReadBodyAsync(Http2Exchange exchange, Memory<byte> buffer)
    {
        while (true)
        {
            ValueTask<bool> readable;
            int count = 0;
            lock (_gate)
            {
                if (exchange.IsGone)
                {
                    throw StreamExchange.ClientGone();
                }

                if (exchange.Input.Length > 0)
                {
                    count = exchange.Input.Read(buffer.Span);
                    exchange.BodyRead += count;
                    GiveCredit(count);
                    exchange.Unacknowledged += count;
                    if (exchange.Unacknowledged >= StreamWindow / 2 && !exchange.RemoteEnded)
                    {
                        QueueWindowUpdate(exchange.StreamId, exchange.Unacknowledged);
                        exchange.ReceiveWindow += exchange.Unacknowledged;
                        exchange.Unacknowledged = 0;
                    }

                    readable = default;
                }
                else if (exchange.RemoteEnded || exchange.IsReadingStopped)
                {
                    return 0;
                }
                else if (exchange.ReadTimedOut)
                {
                    throw new HttpFailure(408, "the request body arrived too slowly");
                }
                else
                {
                    if (exchange.OwesContinue && !exchange.HasStarted)
                    {
                        QueueContinue(exchange.StreamId);
                    }

                    exchange.OwesContinue = false;
                    if (!exchange.IsBodyUntimed)
                    {
                        LimitReadTime(exchange);
                    }

                    readable = exchange.Readable.Arm();
                }
            }

            StartPump();
            if (count > 0)
            {
                if (exchange.RequestContentLength < 0 && exchange.BodyRead > exchange.Location.MaxBodyBytes)
                {
                    throw new HttpFailure(413, "the request body is too large");
                }

                return count;
            }

            _ = await readable.ConfigureAwait(false);
            lock (_gate)
            {
                exchange.ReadDeadline = Never;
            }
        }
    }

    /// <summary>Two limits, as for HTTP/1.1: the wait for the next bytes, and an average rate.</summary>
    private void LimitReadTime(Http2Exchange exchange)
    {
        long now = Now;
        exchange.BodyStartedAt = exchange.BodyStartedAt == 0 ? now : exchange.BodyStartedAt;
        long timeout = exchange.Location.BodyTimeoutMs;
        long allowed = timeout + exchange.BodyRead * 1000 / MinBodyBytesPerSecond - (now - exchange.BodyStartedAt);
        exchange.ReadDeadline = now + Math.Clamp(allowed, 0, timeout);
        ArmTimer(exchange.ReadDeadline);
    }

    public bool IsBodyReady(Http2Exchange exchange)
    {
        lock (_gate)
        {
            return exchange.Input.Length > 0 || exchange.RemoteEnded || exchange.IsGone;
        }
    }

    public void StopReading(Http2Exchange exchange)
    {
        lock (_gate)
        {
            exchange.IsReadingStopped = true;
            exchange.Readable.Set(true);
        }
    }

    // --- Other frames ---

    private void OnPriority(Http2FrameHeader frame, ReadOnlySpan<byte> payload)
    {
        // This kind of priority was given up in RFC 9113. Only its form is checked.
        if (frame.StreamId == 0)
        {
            Fail(Http2Error.Protocol, "a PRIORITY frame without a stream");
        }
        else if (payload.Length != 5)
        {
            Fail(Http2Error.FrameSize, "a PRIORITY frame has the wrong size");
        }
        else if ((BinaryPrimitives.ReadInt32BigEndian(payload) & int.MaxValue) == frame.StreamId)
        {
            Fail(Http2Error.Protocol, "a stream depends on itself");
        }
        else
        {
            Spend(FramePrice);
        }
    }

    private void OnPriorityUpdate(Http2FrameHeader frame, ReadOnlySpan<byte> payload)
    {
        if (frame.StreamId != 0 || payload.Length < 4)
        {
            Fail(frame.StreamId != 0 ? Http2Error.Protocol : Http2Error.FrameSize, "a PRIORITY_UPDATE frame is not valid");
            return;
        }

        lock (_gate)
        {
            SpendLocked(FramePrice);
            if (_streams.TryGetValue(BinaryPrimitives.ReadInt32BigEndian(payload) & int.MaxValue, out Http2Exchange? exchange))
            {
                ReadPriority(exchange, payload[4..]);
            }
        }
    }

    /// <summary>Reads a value such as <c>u=1, i</c>. Anything unknown is ignored, as RFC 9218 demands.</summary>
    private static void ReadPriority(Http2Exchange exchange, ReadOnlySpan<byte> value)
    {
        exchange.HasPriority = true;
        exchange.Urgency = 3;
        exchange.IsIncremental = false;
        foreach (Range range in value.Split((byte)','))
        {
            ReadOnlySpan<byte> part = HttpSyntax.TrimWhitespace(value[range]);
            if (part.Length == 3 && part.StartsWith("u="u8) && part[2] is >= (byte)'0' and <= (byte)'7')
            {
                exchange.Urgency = (byte)(part[2] - '0');
            }
            else if (part.SequenceEqual("i"u8) || part.SequenceEqual("i=?1"u8))
            {
                exchange.IsIncremental = true;
            }
        }
    }

    private void OnReset(Http2FrameHeader frame, ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 4)
        {
            Fail(Http2Error.FrameSize, "a RST_STREAM frame has the wrong size");
            return;
        }

        if (frame.StreamId == 0 || frame.StreamId > _lastStream)
        {
            Fail(Http2Error.Protocol, "a RST_STREAM frame for a stream that does not exist");
            return;
        }

        lock (_gate)
        {
            if (_streams.Remove(frame.StreamId, out Http2Exchange? exchange))
            {
                // Not remembered: the client knows that it has ended the stream, so nothing more may come.
                SpendLocked(ResetPrice);
                Drop(exchange);
            }
            else
            {
                SpendLocked(FramePrice);
            }
        }
    }

    private void OnSettings(Http2FrameHeader frame, ReadOnlySpan<byte> payload)
    {
        if (frame.StreamId != 0)
        {
            Fail(Http2Error.Protocol, "a SETTINGS frame for a stream");
            return;
        }

        if (payload.Length % 6 != 0 || (frame.Has(Http2Flags.Ack) && payload.Length != 0))
        {
            Fail(Http2Error.FrameSize, "a SETTINGS frame has the wrong size");
            return;
        }

        if (frame.Has(Http2Flags.Ack))
        {
            Spend(FramePrice);
            return;
        }

        Http2Error error = Http2Error.None;
        lock (_gate)
        {
            // Each setting can change every stream.
            SpendLocked(_haveSettings ? ResetPrice + payload.Length / 6 : FramePrice);
            _haveSettings = true;
            for (; !payload.IsEmpty && error == Http2Error.None; payload = payload[6..])
            {
                error = Apply((Http2Setting)BinaryPrimitives.ReadUInt16BigEndian(payload), BinaryPrimitives.ReadUInt32BigEndian(payload[2..]));
            }

            if (error == Http2Error.None)
            {
                _ = QueueControl(0, Http2FrameType.Settings, Http2Flags.Ack, 0);
            }
        }

        if (error != Http2Error.None)
        {
            Fail(error, "a setting is not valid");
        }
    }

    private Http2Error Apply(Http2Setting setting, uint value)
    {
        switch (setting)
        {
            case Http2Setting.HeaderTableSize:
                _clearTable |= value < Http2Defaults.HeaderTableSize;
                return Http2Error.None;

            case Http2Setting.EnablePush:
                return value > 1 ? Http2Error.Protocol : Http2Error.None;

            case Http2Setting.MaxFrameSize:
                return value is < Http2Defaults.MaxFrameSize or > Http2Defaults.MaxAllowedFrameSize ? Http2Error.Protocol : Http2Error.None;

            case Http2Setting.InitialWindowSize:
                if (value > int.MaxValue)
                {
                    return Http2Error.FlowControl;
                }

                long change = (long)value - _initialWindow;
                _initialWindow = (int)value;
                foreach (Http2Exchange exchange in _streams.Values)
                {
                    exchange.SendWindow += change;
                    if (exchange.SendWindow > int.MaxValue)
                    {
                        return Http2Error.FlowControl;
                    }
                }

                return Http2Error.None;

            default:
                return Http2Error.None;
        }
    }

    private void OnPing(Http2FrameHeader frame, ReadOnlySpan<byte> payload)
    {
        if (frame.StreamId != 0 || payload.Length != 8)
        {
            Fail(frame.StreamId != 0 ? Http2Error.Protocol : Http2Error.FrameSize, "a PING frame is not valid");
            return;
        }

        lock (_gate)
        {
            SpendLocked(FramePrice);
            if (!frame.Has(Http2Flags.Ack))
            {
                payload.CopyTo(QueueControl(8, Http2FrameType.Ping, Http2Flags.Ack, 0));
            }
            else if (_retiring && payload.SequenceEqual(RetirePing))
            {
                GoAway(Http2Error.None);
            }
        }
    }

    private void OnWindowUpdate(Http2FrameHeader frame, ReadOnlySpan<byte> payload)
    {
        if (payload.Length != 4)
        {
            Fail(Http2Error.FrameSize, "a WINDOW_UPDATE frame has the wrong size");
            return;
        }

        int added = BinaryPrimitives.ReadInt32BigEndian(payload) & int.MaxValue;
        Http2Error error = Http2Error.None;
        lock (_gate)
        {
            SpendLocked(FramePrice);
            if (frame.StreamId == 0)
            {
                _sendWindow += added;
                error = added == 0 ? Http2Error.Protocol : _sendWindow > int.MaxValue ? Http2Error.FlowControl : Http2Error.None;
            }
            else if (frame.StreamId > _lastStream)
            {
                error = Http2Error.Protocol;
            }
            else if (_streams.TryGetValue(frame.StreamId, out Http2Exchange? exchange))
            {
                exchange.SendWindow += added;
                if (added == 0 || exchange.SendWindow > int.MaxValue)
                {
                    Reset(exchange, added == 0 ? Http2Error.Protocol : Http2Error.FlowControl);
                }
            }
        }

        if (error != Http2Error.None)
        {
            Fail(error, "a WINDOW_UPDATE frame is not valid");
        }
    }

    private void OnGoAway(Http2FrameHeader frame)
    {
        if (frame.StreamId != 0 || frame.Length < 8)
        {
            Fail(frame.StreamId != 0 ? Http2Error.Protocol : Http2Error.FrameSize, "a GOAWAY frame is not valid");
            return;
        }

        // The client opens no more streams, but still takes the answers to those it has.
        lock (_gate)
        {
            GoAway(Http2Error.None);
        }
    }
}
