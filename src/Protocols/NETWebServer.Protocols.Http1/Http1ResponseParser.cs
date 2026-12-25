using System.Text;

namespace NETWebServer.Protocols.Http1;

/// <summary>How the end of a response body is found.</summary>
public enum ResponseBody : byte
{
    None,
    KnownLength,
    Chunked,

    /// <summary>The body ends when the connection does.</summary>
    UntilClose,
}

/// <summary>
/// Parses the status line and headers of a response from another server. It is as strict as
/// <see cref="Http1RequestParser"/>: a response that two programs could read in two ways is refused.
/// </summary>
public sealed class Http1ResponseParser
{
    public const int MaxHeadBytes = Http1RequestParser.MaxHeadBytes;

    private readonly HeaderField[] _headers;
    private int _headerCount;
    private int _lineStart;
    private int _scanned;
    private bool _haveStatusLine;
    private bool _close;
    private bool _keepAlive;

    public Http1ResponseParser(int maxHeaders)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxHeaders, 1);
        _headers = new HeaderField[maxHeaders];
        Reset();
    }

    public Http1Error Error { get; private set; }

    /// <summary>The length of the head, valid after <see cref="ParseStatus.Done"/>.</summary>
    public int Consumed { get; private set; }

    public int Status { get; private set; }

    /// <summary>0 for HTTP/1.0 and 1 for HTTP/1.1.</summary>
    public int MinorVersion { get; private set; }

    public ReadOnlySpan<HeaderField> Headers => _headers.AsSpan(0, _headerCount);

    /// <summary>The declared body length, or -1 when there is none. For an answer to HEAD it describes the body of GET.</summary>
    public long ContentLength { get; private set; }

    public bool IsChunked { get; private set; }

    /// <summary>Whether the other server lets the connection stay open.</summary>
    public bool KeepAlive => !_close && (MinorVersion == 1 || _keepAlive);

    /// <summary>Whether the Connection header names Upgrade.</summary>
    public bool WantsUpgrade { get; private set; }

    public void Reset()
    {
        _headerCount = 0;
        _lineStart = 0;
        _scanned = 0;
        _haveStatusLine = false;
        _close = false;
        _keepAlive = false;
        Error = Http1Error.None;
        Consumed = 0;
        Status = 0;
        MinorVersion = 1;
        ContentLength = -1;
        IsChunked = false;
        WantsUpgrade = false;
    }

    /// <summary>How the body is framed, following RFC 9112, section 6.3.</summary>
    /// <param name="toHead">Whether the request was HEAD.</param>
    public ResponseBody BodyOf(bool toHead)
    {
        if (toHead || Status is < 200 or 204 or 304)
        {
            return ResponseBody.None;
        }

        return IsChunked ? ResponseBody.Chunked
            : ContentLength < 0 ? ResponseBody.UntilClose
            : ContentLength == 0 ? ResponseBody.None
            : ResponseBody.KnownLength;
    }

    /// <param name="buffer">Everything received so far, starting at the first byte of the response.</param>
    /// <param name="maxHeadBytes">The configured limit for the whole head.</param>
    public ParseStatus Parse(ReadOnlySpan<byte> buffer, int maxHeadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxHeadBytes, MaxHeadBytes);
        if (buffer.Length > maxHeadBytes)
        {
            buffer = buffer[..maxHeadBytes];
        }

        // Refuse something that is not HTTP at once instead of waiting for a line end.
        if (!_haveStatusLine && !"HTTP/1."u8.StartsWith(buffer[..Math.Min(buffer.Length, 7)]))
        {
            return Fail(Http1Error.InvalidStatusLine);
        }

        while (true)
        {
            int feed = buffer[_scanned..].IndexOf((byte)'\n');
            if (feed < 0)
            {
                _scanned = buffer.Length;
                return buffer.Length == maxHeadBytes ? Fail(Http1Error.HeadTooLarge) : ParseStatus.NeedMore;
            }

            feed += _scanned;
            _scanned = feed + 1;
            if (feed == _lineStart || buffer[feed - 1] != '\r')
            {
                return Fail(Http1Error.BareLineFeed);
            }

            var line = new ByteRange((ushort)_lineStart, (ushort)(feed - 1 - _lineStart));
            _lineStart = _scanned;
            if (line.Length == 0 && _haveStatusLine)
            {
                Consumed = _scanned;
                return Finish() ? ParseStatus.Done : ParseStatus.Error;
            }

            if (!(_haveStatusLine ? ParseHeader(buffer, line) : ParseStatusLine(line.In(buffer))))
            {
                return ParseStatus.Error;
            }
        }
    }

    /// <summary>Whether the Connection header names this header, so that it is only for this connection.</summary>
    /// <param name="buffer">The buffer that was parsed.</param>
    /// <param name="name">The name of a header.</param>
    public bool IsNamedByConnection(ReadOnlySpan<byte> buffer, ReadOnlySpan<byte> name) =>
        ConnectionOptions.Contains(Headers, buffer, name);

    private bool ParseStatusLine(ReadOnlySpan<byte> line)
    {
        _haveStatusLine = true;

        // "HTTP/1.1 200" with or without a reason. The reason is not used, but it must not hold control characters.
        if (line.Length < 12 || !line.StartsWith("HTTP/1."u8) || line[7] is not ((byte)'0' or (byte)'1') || line[8] != ' '
            || !HttpSyntax.TryParseLength(line.Slice(9, 3), out long status) || status < 100
            || (line.Length > 12 && line[12] != ' ')
            || !HttpSyntax.IsFieldValue(line[12..]))
        {
            return Refuse(Http1Error.InvalidStatusLine);
        }

        MinorVersion = line[7] - '0';
        Status = (int)status;
        return true;
    }

    private bool ParseHeader(ReadOnlySpan<byte> buffer, ByteRange line)
    {
        Http1Error error = HeaderLine.Parse(buffer, line, out HeaderField field);
        if (error != Http1Error.None)
        {
            return Refuse(error);
        }

        if (_headerCount == _headers.Length)
        {
            return Refuse(Http1Error.TooManyHeaders);
        }

        _headers[_headerCount++] = field;
        ReadOnlySpan<byte> value = field.Value.In(buffer);
        switch (field.Known)
        {
            case KnownHeader.ContentLength when ContentLength >= 0:
                return Refuse(Http1Error.DuplicateContentLength);

            case KnownHeader.ContentLength:
                if (!HttpSyntax.TryParseLength(value, out long length))
                {
                    return Refuse(Http1Error.InvalidContentLength);
                }

                ContentLength = length;
                return true;

            case KnownHeader.TransferEncoding when IsChunked:
                return Refuse(Http1Error.DuplicateTransferEncoding);

            case KnownHeader.TransferEncoding:
                IsChunked = true;
                return Ascii.EqualsIgnoreCase(value, "chunked"u8) || Refuse(Http1Error.UnsupportedTransferEncoding);

            case KnownHeader.Connection:
                if (!ConnectionOptions.Read(value, ref _close, ref _keepAlive, out bool upgrade))
                {
                    return Refuse(Http1Error.InvalidConnectionHeader);
                }

                WantsUpgrade |= upgrade;
                return true;

            default:
                return true;
        }
    }

    private bool Finish()
    {
        if (!IsChunked)
        {
            return true;
        }

        if (ContentLength >= 0)
        {
            return Refuse(Http1Error.ContentLengthWithTransferEncoding);
        }

        return MinorVersion == 1 || Refuse(Http1Error.TransferEncodingInHttp10);
    }

    private ParseStatus Fail(Http1Error error)
    {
        Error = error;
        return ParseStatus.Error;
    }

    private bool Refuse(Http1Error error)
    {
        Error = error;
        return false;
    }
}
