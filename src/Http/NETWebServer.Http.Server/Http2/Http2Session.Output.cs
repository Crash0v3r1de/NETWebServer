using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Protocols.Http1;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Http.Server;

/// <content>Sending. Whoever has something to send starts the pump, which ends when nothing is left.</content>
internal sealed partial class Http2Session
{
    /// <summary>A client that does not read may cause no more waiting answers than this.</summary>
    private const int MaxControlBytes = 8 * 1024;

    private readonly List<Http2Exchange> _sending = [];
    private readonly List<Http2Exchange> _batch = [];

    // Used only by the pump.
    private readonly List<Http2Exchange> _over = [];
    private byte[] _control = new byte[64];
    private int _controlLength;
    private bool _pumping;
    private bool _shutDown;
    private bool _clearTable;
    private long _turns;
    private long _sendWindow = Http2Defaults.WindowSize;
    private int _initialWindow = Http2Defaults.WindowSize;

    /// <summary>Sends parts of a response, and returns once they are copied. Returns false if the client is gone.</summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<bool> SendAsync(Http2Exchange exchange, bool head, ReadOnlyMemory<byte> data, bool end)
    {
        ValueTask<bool> written;
        lock (_gate)
        {
            if (exchange.IsGone)
            {
                return false;
            }

            if (exchange.LocalEnded || (!head && data.IsEmpty && !end))
            {
                return true;
            }

            exchange.HeadPending = head;
            exchange.DataPending = data;
            exchange.EndPending = end;
            written = exchange.Written.Arm();
            _sending.Add(exchange);
            exchange.WriteProgress = 0;
            exchange.WriteDeadline = Now + (exchange.Location ?? exchange.Server.Root).SendTimeoutMs;
            ArmTimer(exchange.WriteDeadline);
        }

        StartPump();
        return await written.ConfigureAwait(false);
    }

    private void StartPump()
    {
        lock (_gate)
        {
            if (_pumping || !HasWork())
            {
                return;
            }

            _pumping = true;
        }

        _ = PumpAsync();
    }

    private bool HasWork()
    {
        if (_controlLength > 0 || MustShutDown)
        {
            return true;
        }

        foreach (Http2Exchange exchange in _sending)
        {
            if (exchange.IsSendable(_sendWindow))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Everything is answered, and the client was told that no more requests are accepted.</summary>
    private bool MustShutDown => _closing && !_shutDown && !_ended && _running == 0 && _sending.Count == 0;

    private async Task PumpAsync()
    {
        BufferLease output = default;
        try
        {
            if (!_endpoint.Buffers.TryRent(BufferSize.Large, out output))
            {
                _endpoint.Log.Write(LogLevel.Error, LogEvent.ConnectionRefusedMemory, "the memory budget is used up; closing a connection");
                _transport.Abort();
            }

            while (true)
            {
                int length = 0;
                bool shutDown = false;
                lock (_gate)
                {
                    if (!output.IsEmpty)
                    {
                        length = Fill(output.Span);
                    }

                    if (length == 0)
                    {
                        shutDown = MustShutDown;
                        if (!shutDown)
                        {
                            _pumping = false;
                            CheckDrained();
                            return;
                        }

                        _shutDown = true;
                        _lingerDeadline = Now + LingerMs;
                        ArmTimer(_lingerDeadline);
                    }
                }

                if (shutDown)
                {
                    await _transport.ShutdownSendAsync().ConfigureAwait(false);
                    continue;
                }

                bool sent = await TransmitAsync(output.Memory[..length]).ConfigureAwait(false);
                BatchDone(sent);
                if (!sent)
                {
                    // The reader ends too, and drops all streams.
                    _transport.Abort();
                }
            }
        }
        catch (Exception e)
        {
            _endpoint.Log.Write(LogLevel.Critical, LogEvent.UnhandledError, "a connection failed because of an error in the server", e);
            _transport.Abort();
            BatchDone(false);
            lock (_gate)
            {
                _pumping = false;
                CheckDrained();
            }
        }
        finally
        {
            output.Return();
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<bool> TransmitAsync(ReadOnlyMemory<byte> data)
    {
        while (!data.IsEmpty)
        {
            ValueTask<IoResult> pending = _transport.SendAsync(data);
            if (!pending.IsCompleted)
            {
                lock (_gate)
                {
                    _sendDeadline = Now + Server.Root.SendTimeoutMs;
                    ArmTimer(_sendDeadline);
                }
            }

            IoResult result = await pending.ConfigureAwait(false);
            _sendDeadline = Never;
            if (!result.Ok || result.Bytes <= 0)
            {
                return false;
            }

            data = data[result.Bytes..];
        }

        return true;
    }

    /// <summary>Counts what was sent, and ends the requests that waited only for that.</summary>
    private void BatchDone(bool sent)
    {
        lock (_gate)
        {
            foreach (Http2Exchange exchange in _batch)
            {
                if (sent)
                {
                    exchange.BatchSent();
                }
                else
                {
                    exchange.BatchDropped();
                }

                if (exchange.IsHandlerDone)
                {
                    _over.Add(exchange);
                }
            }

            _batch.Clear();
        }

        if (_over.Count == 0)
        {
            return;
        }

        foreach (Http2Exchange exchange in _over)
        {
            Finish(exchange);
        }

        lock (_gate)
        {
            _running -= _over.Count;
        }

        _over.Clear();
    }

    // --- The output buffer ---

    /// <summary>Copies as much as possible into the output buffer. Returns the number of bytes.</summary>
    private int Fill(Span<byte> output)
    {
        int length = _controlLength;
        _control.AsSpan(0, length).CopyTo(output);
        _controlLength = 0;
        if (_control.Length > 1024)
        {
            _control = new byte[64];
        }

        while (Next() is { } exchange)
        {
            int written = Write(exchange, output[length..]);
            if (written == 0)
            {
                if (length > 0)
                {
                    break;
                }

                // Not even an empty buffer has room for it.
                Reset(exchange, Http2Error.Internal);
                continue;
            }

            length += written;
            exchange.LastServed = ++_turns;
            if (!exchange.InBatch)
            {
                exchange.InBatch = true;
                _batch.Add(exchange);
            }

            if (!exchange.HasPending)
            {
                _ = _sending.Remove(exchange);
                exchange.WriteDeadline = Never;
                exchange.Written.Set(true);
            }
        }

        return length;
    }

    /// <summary>
    /// Chooses who may send: the most urgent first (RFC 9218). Streams of one urgency take turns,
    /// except that those with a priority that does not say "incremental" are sent one after another.
    /// </summary>
    private Http2Exchange? Next()
    {
        Http2Exchange? best = null;
        foreach (Http2Exchange exchange in _sending)
        {
            if (exchange.IsSendable(_sendWindow) && (best is null || IsBefore(exchange, best)))
            {
                best = exchange;
            }
        }

        return best;
    }

    private static bool IsBefore(Http2Exchange left, Http2Exchange right)
    {
        if (left.Urgency != right.Urgency)
        {
            return left.Urgency < right.Urgency;
        }

        bool leftInOrder = left.HasPriority && !left.IsIncremental;
        bool rightInOrder = right.HasPriority && !right.IsIncremental;
        return leftInOrder && rightInOrder ? left.StreamId < right.StreamId : left.LastServed < right.LastServed;
    }

    /// <summary>Writes one frame of data, with the head before it. Returns zero if there is no room.</summary>
    private int Write(Http2Exchange exchange, Span<byte> output)
    {
        int length = 0;
        if (exchange.HeadPending)
        {
            bool ends = exchange.EndPending && exchange.DataPending.IsEmpty && exchange.Trailers.IsEmpty;
            length = WriteHead(exchange, output, ends);
            if (length == 0)
            {
                return 0;
            }

            exchange.HeadPending = false;
            exchange.BatchHead += length;
            if (ends)
            {
                exchange.EndPending = false;
                exchange.LocalEnded = true;
                return length;
            }
        }

        if (exchange.DataPending.IsEmpty && exchange.EndPending && !exchange.Trailers.IsEmpty)
        {
            int trailers = WriteTrailers(exchange, output[length..]);
            exchange.BatchFraming += trailers;
            if (trailers > 0)
            {
                exchange.EndPending = false;
                exchange.LocalEnded = true;
            }

            return length + trailers;
        }

        ReadOnlyMemory<byte> data = exchange.DataPending;
        long allowed = Math.Min(Math.Min(exchange.SendWindow, _sendWindow), Http2Defaults.MaxFrameSize);
        int room = output.Length - length - Http2FrameHeader.Size;
        int count = (int)Math.Min(Math.Min(data.Length, allowed), room);

        // Small frames only because the buffer is nearly full would waste bytes.
        if (count < 0 || (count < data.Length && count == room && room < 1024) || (count == 0 && (!data.IsEmpty || !exchange.EndPending)))
        {
            return length;
        }

        bool last = count == data.Length && exchange.EndPending && exchange.Trailers.IsEmpty;
        new Http2FrameHeader(count, Http2FrameType.Data, last ? Http2Flags.EndStream : Http2Flags.None, exchange.StreamId).Write(output[length..]);
        data.Span[..count].CopyTo(output[(length + Http2FrameHeader.Size)..]);
        exchange.DataPending = data[count..];
        exchange.SendWindow -= count;
        _sendWindow -= count;
        exchange.BatchBody += count;
        exchange.BatchFraming += Http2FrameHeader.Size;
        exchange.WriteProgress += count;
        if (exchange.WriteProgress >= MinProgressBytes)
        {
            exchange.WriteProgress = 0;
            exchange.WriteDeadline = Now + (exchange.Location ?? exchange.Server.Root).SendTimeoutMs;
        }

        if (last)
        {
            exchange.EndPending = false;
            exchange.LocalEnded = true;
        }

        // Clients answer data with window updates, so sending pays for them.
        AddCredit(2);
        return length + Http2FrameHeader.Size + count;
    }

    private int WriteHead(Http2Exchange exchange, Span<byte> output, bool ends)
    {
        if (output.Length < 256)
        {
            return 0;
        }

        var writer = new ByteWriter(output[Http2FrameHeader.Size..]);
        if (_clearTable)
        {
            // The client made its table smaller. Nothing was ever stored there.
            writer.Append(0x20);
        }

        HpackEncoder.WriteStatus(ref writer, exchange.Status);
        LocationSettings location = exchange.Location ?? exchange.Server.Root;
        if (location.ServerTokens != ServerTokens.None)
        {
            ReadOnlySpan<byte> line = location.ServerTokens == ServerTokens.On ? _endpoint.ServerHeader : "Server: NETWebServer\r\n"u8;
            HpackEncoder.Write(ref writer, "server"u8, line[8..^2]);
        }

        if (exchange.Date is { } made)
        {
            Span<byte> date = stackalloc byte[HttpDate.Length];
            HttpDate.Write(date, made);
            HpackEncoder.Write(ref writer, "date"u8, date);
        }
        else
        {
            HpackEncoder.Write(ref writer, "date"u8, _endpoint.Date.Bytes[6..^2]);
        }

        if (!exchange.ContentType.IsEmpty)
        {
            HpackEncoder.Write(ref writer, "content-type"u8, exchange.ContentType.Span);
        }

        if (exchange.ContentLength is { } length && exchange.Status is not (204 or 304))
        {
            Span<byte> digits = stackalloc byte[20];
            var number = new ByteWriter(digits);
            number.Append(length);
            HpackEncoder.Write(ref writer, "content-length"u8, number.Written);
        }

        WriteLines(ref writer, exchange.ResponseHeaders);
        if (writer.Truncated)
        {
            return 0;
        }

        int written = WriteBlock(output, writer.Length, exchange.StreamId, ends);
        if (written > 0)
        {
            _clearTable = false;
        }

        return written;
    }

    private int WriteTrailers(Http2Exchange exchange, Span<byte> output)
    {
        if (output.Length < 256)
        {
            return 0;
        }

        var writer = new ByteWriter(output[Http2FrameHeader.Size..]);
        if (_clearTable)
        {
            writer.Append(0x20);
        }

        WriteLines(ref writer, exchange.Trailers.Span);
        int written = writer.Truncated ? 0 : WriteBlock(output, writer.Length, exchange.StreamId, ends: true);
        _clearTable &= written == 0;
        return written;
    }

    private static void WriteLines(ref ByteWriter writer, ReadOnlySpan<byte> rest)
    {
        while (!rest.IsEmpty)
        {
            int end = rest.IndexOf("\r\n"u8);
            int colon = rest.IndexOf((byte)':');
            ReadOnlySpan<byte> name = rest[..colon];
            ReadOnlySpan<byte> value = HttpSyntax.TrimWhitespace(rest[(colon + 1)..end]);
            if (!HeaderRules.IsForbidden(name, value))
            {
                HpackEncoder.Write(ref writer, name, value, isSecret: System.Text.Ascii.EqualsIgnoreCase(name, "set-cookie"u8));
            }

            rest = rest[(end + 2)..];
        }
    }

    /// <summary>Puts frame headers around a header block that starts after the room for the first one. Returns zero if there is no room.</summary>
    private static int WriteBlock(Span<byte> output, int blockLength, int streamId, bool ends)
    {
        Http2Flags flags = ends ? Http2Flags.EndStream : Http2Flags.None;
        int first = Math.Min(blockLength, Http2Defaults.MaxFrameSize);
        int rest = blockLength - first;
        new Http2FrameHeader(first, Http2FrameType.Headers, rest == 0 ? flags | Http2Flags.EndHeaders : flags, streamId).Write(output);
        int length = Http2FrameHeader.Size + first;
        if (rest == 0)
        {
            return length;
        }

        // The output buffer holds less than two full frames, so one more is enough.
        if (length + Http2FrameHeader.Size + rest > output.Length)
        {
            return 0;
        }

        output.Slice(length, rest).CopyTo(output[(length + Http2FrameHeader.Size)..]);
        new Http2FrameHeader(rest, Http2FrameType.Continuation, Http2Flags.EndHeaders, streamId).Write(output[length..]);
        return length + Http2FrameHeader.Size + rest;
    }

    // --- Frames about the connection ---

    private Span<byte> QueueControl(int payload, Http2FrameType type, Http2Flags flags, int streamId)
    {
        int needed = _controlLength + Http2FrameHeader.Size + payload;
        if (needed > _control.Length)
        {
            Array.Resize(ref _control, Math.Max(needed, _control.Length * 2));
        }

        new Http2FrameHeader(payload, type, flags, streamId).Write(_control.AsSpan(_controlLength));
        Span<byte> result = _control.AsSpan(_controlLength + Http2FrameHeader.Size, payload);
        _controlLength = needed;
        if (needed > MaxControlBytes)
        {
            _isFlooded = true;
        }

        return result;
    }

    private void QueueFirstFrames()
    {
        Span<byte> settings = QueueControl(18, Http2FrameType.Settings, Http2Flags.None, 0);
        WriteSetting(settings, Http2Setting.MaxConcurrentStreams, _maxStreams);
        WriteSetting(settings[6..], Http2Setting.InitialWindowSize, StreamWindow);
        WriteSetting(settings[12..], Http2Setting.MaxHeaderListSize, Server.MaxHeadBytes);
        QueueWindowUpdate(0, ConnectionWindow - Http2Defaults.WindowSize);
    }

    private static void WriteSetting(Span<byte> destination, Http2Setting setting, int value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(destination, (ushort)setting);
        BinaryPrimitives.WriteInt32BigEndian(destination[2..], value);
    }

    private void QueueWindowUpdate(int streamId, int bytes) =>
        BinaryPrimitives.WriteInt32BigEndian(QueueControl(4, Http2FrameType.WindowUpdate, Http2Flags.None, streamId), bytes);

    private void QueueReset(int streamId, Http2Error error) =>
        BinaryPrimitives.WriteInt32BigEndian(QueueControl(4, Http2FrameType.ResetStream, Http2Flags.None, streamId), (int)error);

    private void QueueGoAway(Http2Error error, int lastStream)
    {
        Span<byte> payload = QueueControl(8, Http2FrameType.GoAway, Http2Flags.None, 0);
        BinaryPrimitives.WriteInt32BigEndian(payload, lastStream);
        BinaryPrimitives.WriteInt32BigEndian(payload[4..], (int)error);
    }

    private void QueueContinue(int streamId)
    {
        Span<byte> block = stackalloc byte[8];
        var writer = new ByteWriter(block);
        HpackEncoder.WriteStatus(ref writer, 100);
        writer.Written.CopyTo(QueueControl(writer.Length, Http2FrameType.Headers, Http2Flags.EndHeaders, streamId));
    }
}
