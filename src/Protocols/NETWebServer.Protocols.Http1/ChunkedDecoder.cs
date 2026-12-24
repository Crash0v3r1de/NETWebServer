namespace NETWebServer.Protocols.Http1;

public enum ChunkStatus
{
    /// <summary>All input was used and the body is not finished.</summary>
    NeedMore,

    /// <summary>Body data was found.</summary>
    Data,

    /// <summary>The body, including trailers, is complete.</summary>
    Done,
    Error,
}

/// <summary>
/// Decodes a chunked body without copying it. Trailers are checked and then discarded, because no
/// feature may treat them as headers.
/// </summary>
public struct ChunkedDecoder
{
    /// <summary>For the whole body, so that tiny chunks with long extensions cannot waste work.</summary>
    public const int MaxExtensionBytes = 4096;

    public const int MaxTrailerBytes = 8192;

    // 15 hexadecimal digits cannot overflow a signed 64-bit number.
    private const int MaxSizeDigits = 15;

    private State _state;
    private long _remaining;
    private int _digits;
    private int _extensionBytes;
    private int _trailerBytes;

    private enum State : byte
    {
        Size,
        Extension,
        SizeLineFeed,
        Data,
        DataReturn,
        DataLineFeed,
        TrailerStart,
        TrailerName,
        TrailerValue,
        TrailerLineFeed,
        FinalLineFeed,
        Done,
        Failed,
    }

    public Http1Error Error { get; private set; }

    /// <summary>Reads until it finds data, the end, an error or the end of the input.</summary>
    /// <param name="input">Received bytes that were not consumed yet.</param>
    /// <param name="consumed">How many bytes were used, including the data.</param>
    /// <param name="data">The body data inside the input, when the result is <see cref="ChunkStatus.Data"/>.</param>
    public ChunkStatus Read(ReadOnlySpan<byte> input, out int consumed, out Range data)
    {
        consumed = 0;
        data = default;
        while (_state is not (State.Done or State.Failed))
        {
            if (consumed == input.Length)
            {
                return ChunkStatus.NeedMore;
            }

            if (_state == State.Data)
            {
                int length = (int)Math.Min(_remaining, input.Length - consumed);
                data = consumed..(consumed + length);
                consumed += length;
                _remaining -= length;
                if (_remaining == 0)
                {
                    _state = State.DataReturn;
                }

                return ChunkStatus.Data;
            }

            Step(input[consumed++]);
        }

        return _state == State.Done ? ChunkStatus.Done : ChunkStatus.Error;
    }

    private void Step(byte b)
    {
        switch (_state)
        {
            case State.Size:
                OnSize(b);
                break;

            case State.Extension:
                if (b == '\r')
                {
                    _state = State.SizeLineFeed;
                }
                else if (!HttpSyntax.IsFieldValueByte(b))
                {
                    // Above all a line feed without a carriage return (CVE-2025-55315).
                    Fail(Http1Error.InvalidChunkExtension);
                }
                else if (++_extensionBytes > MaxExtensionBytes)
                {
                    Fail(Http1Error.ChunkExtensionsTooLarge);
                }

                break;

            case State.SizeLineFeed:
                Expect(b, '\n', _remaining == 0 ? State.TrailerStart : State.Data, Http1Error.InvalidChunkSize);
                _digits = 0;
                break;

            case State.DataReturn:
                Expect(b, '\r', State.DataLineFeed, Http1Error.InvalidChunkEnd);
                break;

            case State.DataLineFeed:
                Expect(b, '\n', State.Size, Http1Error.InvalidChunkEnd);
                break;

            case State.FinalLineFeed:
                Expect(b, '\n', State.Done, Http1Error.InvalidTrailer);
                break;

            default:
                OnTrailer(b);
                break;
        }
    }

    private void OnSize(byte b)
    {
        if (char.IsAsciiHexDigit((char)b))
        {
            if (++_digits > MaxSizeDigits)
            {
                Fail(Http1Error.InvalidChunkSize);
                return;
            }

            int digit = b <= '9' ? b - '0' : (b | 0x20) - 'a' + 10;
            _remaining = _digits == 1 ? digit : _remaining * 16 + digit;
        }
        else if (_digits > 0 && b == '\r')
        {
            _state = State.SizeLineFeed;
        }
        else if (_digits > 0 && b == ';')
        {
            _state = State.Extension;
        }
        else
        {
            Fail(Http1Error.InvalidChunkSize);
        }
    }

    private void OnTrailer(byte b)
    {
        if (++_trailerBytes > MaxTrailerBytes)
        {
            Fail(Http1Error.TrailersTooLarge);
            return;
        }

        switch (_state)
        {
            case State.TrailerStart when b == '\r':
                _state = State.FinalLineFeed;
                break;
            case State.TrailerStart when HttpSyntax.IsTokenByte(b):
                _state = State.TrailerName;
                break;
            case State.TrailerName when b == ':':
                _state = State.TrailerValue;
                break;
            case State.TrailerName when HttpSyntax.IsTokenByte(b):
                break;
            case State.TrailerValue when b == '\r':
                _state = State.TrailerLineFeed;
                break;
            case State.TrailerValue when HttpSyntax.IsFieldValueByte(b):
                break;
            case State.TrailerLineFeed when b == '\n':
                _state = State.TrailerStart;
                break;
            default:
                Fail(Http1Error.InvalidTrailer);
                break;
        }
    }

    private void Expect(byte actual, char expected, State next, Http1Error error)
    {
        if (actual == expected)
        {
            _state = next;
        }
        else
        {
            Fail(error);
        }
    }

    private void Fail(Http1Error error)
    {
        Error = error;
        _state = State.Failed;
    }
}
