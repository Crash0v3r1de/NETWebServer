using System.Text;

namespace NETWebServer.Protocols.Http1;

public enum ParseStatus
{
    NeedMore,
    Done,
    Error,
}

public enum HttpMethod : byte
{
    Other,
    Get,
    Head,
    Post,
    Put,
    Delete,
    Options,
    Patch,
    Trace,
    Connect,
}

public enum TargetForm : byte
{
    /// <summary><c>/path?query</c></summary>
    Origin,

    /// <summary><c>http://host/path?query</c></summary>
    Absolute,

    /// <summary><c>host:port</c>, only for CONNECT.</summary>
    Authority,

    /// <summary><c>*</c>, only for OPTIONS.</summary>
    Asterisk,
}

/// <summary>A part of the buffer that holds the request head. The head is limited to 32 KB, so 16 bits are enough.</summary>
public readonly record struct ByteRange(ushort Start, ushort Length)
{
    public ReadOnlySpan<byte> In(ReadOnlySpan<byte> buffer) => buffer.Slice(Start, Length);
}

public readonly record struct HeaderField(ByteRange Name, ByteRange Value, KnownHeader Known);

/// <summary>
/// Parses a request line and headers. The caller passes the same buffer again with more bytes
/// after <see cref="ParseStatus.NeedMore"/>; lines that were already checked are not read again,
/// so slow senders cannot make parsing expensive.
/// </summary>
public sealed class Http1RequestParser
{
    /// <summary>The largest head any configuration can allow.</summary>
    public const int MaxHeadBytes = 32 * 1024;

    private readonly HeaderField[] _headers;
    private int _headerCount;
    private int _lineStart;
    private int _scanned;
    private bool _haveRequestLine;
    private bool _skippedEmptyLine;
    private int _hostIndex;
    private bool _close;
    private bool _keepAlive;

    public Http1RequestParser(int maxHeaders)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxHeaders, 1);
        _headers = new HeaderField[maxHeaders];
        Reset();
    }

    public Http1Error Error { get; private set; }

    /// <summary>The length of the head, valid after <see cref="ParseStatus.Done"/>.</summary>
    public int Consumed { get; private set; }

    /// <summary>The bytes read so far. After an error: up to the end of the line that was refused.</summary>
    public int Examined => _scanned;

    /// <summary>Whether any byte of a request has arrived, not counting an empty line before it.</summary>
    public bool Started { get; private set; }

    public HttpMethod Method { get; private set; }

    public ByteRange MethodName { get; private set; }

    /// <summary>The target exactly as it was sent.</summary>
    public ByteRange Target { get; private set; }

    public TargetForm Form { get; private set; }

    /// <summary>The path and query. Empty for <c>http://host</c>, <c>*</c> and CONNECT.</summary>
    public ByteRange PathAndQuery { get; private set; }

    /// <summary>The host the request is for, from the target or the Host header. Empty only for HTTP/1.0.</summary>
    public ByteRange Host { get; private set; }

    /// <summary>Whether an absolute target names the https scheme.</summary>
    public bool TargetIsHttps { get; private set; }

    /// <summary>0 for HTTP/1.0 and 1 for HTTP/1.1.</summary>
    public int MinorVersion { get; private set; }

    public ReadOnlySpan<HeaderField> Headers => _headers.AsSpan(0, _headerCount);

    /// <summary>The declared body length, or -1 when there is none.</summary>
    public long ContentLength { get; private set; }

    public bool IsChunked { get; private set; }

    public bool HasBody => IsChunked || ContentLength > 0;

    /// <summary>Whether the client asked for the connection to stay open, by header or by version.</summary>
    public bool KeepAlive => !_close && (MinorVersion == 1 || _keepAlive);

    public bool ExpectsContinue { get; private set; }

    /// <summary>Whether the Connection header names Upgrade.</summary>
    public bool WantsUpgrade { get; private set; }

    public void Reset()
    {
        _headerCount = 0;
        _lineStart = 0;
        _scanned = 0;
        _haveRequestLine = false;
        _skippedEmptyLine = false;
        _hostIndex = -1;
        _close = false;
        _keepAlive = false;
        Error = Http1Error.None;
        Consumed = 0;
        Started = false;
        Method = HttpMethod.Other;
        MethodName = default;
        Target = default;
        Form = TargetForm.Origin;
        PathAndQuery = default;
        Host = default;
        TargetIsHttps = false;
        MinorVersion = 1;
        ContentLength = -1;
        IsChunked = false;
        ExpectsContinue = false;
        WantsUpgrade = false;
    }

    /// <param name="buffer">Everything received so far, starting at the first byte of the request.</param>
    /// <param name="maxHeadBytes">The configured limit for the whole head.</param>
    public ParseStatus Parse(ReadOnlySpan<byte> buffer, int maxHeadBytes)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxHeadBytes, MaxHeadBytes);
        if (buffer.Length > maxHeadBytes)
        {
            // Bytes past the limit belong to the body or the next request, or the head is too large.
            buffer = buffer[..maxHeadBytes];
        }

        while (true)
        {
            int feed = buffer[_scanned..].IndexOf((byte)'\n');
            if (feed < 0)
            {
                _scanned = buffer.Length;
                return Incomplete(buffer, maxHeadBytes);
            }

            feed += _scanned;
            _scanned = feed + 1;
            if (feed == _lineStart || buffer[feed - 1] != '\r')
            {
                return Fail(Http1Error.BareLineFeed);
            }

            var line = new ByteRange((ushort)_lineStart, (ushort)(feed - 1 - _lineStart));
            _lineStart = _scanned;
            if (line.Length == 0)
            {
                if (_haveRequestLine)
                {
                    Consumed = _scanned;
                    return Finish(buffer) ? ParseStatus.Done : ParseStatus.Error;
                }

                // RFC 9112, 2.2: one empty line before a request is allowed for old clients.
                if (_skippedEmptyLine)
                {
                    return Fail(Http1Error.InvalidRequestLine);
                }

                _skippedEmptyLine = true;
            }
            else if (!(_haveRequestLine ? ParseHeader(buffer, line) : ParseRequestLine(buffer, line)))
            {
                return ParseStatus.Error;
            }
        }
    }

    private ParseStatus Incomplete(ReadOnlySpan<byte> buffer, int maxHeadBytes)
    {
        if (!_haveRequestLine && buffer.Length > _lineStart)
        {
            // Refuse other protocols at once instead of waiting for a line that never ends. A TLS
            // handshake, for example, starts with byte 0x16. A CR may be the allowed empty line.
            byte first = buffer[_lineStart];
            bool maybeEmptyLine = first == '\r' && !_skippedEmptyLine && buffer.Length == _lineStart + 1;
            if (!HttpSyntax.IsTokenByte(first) && !maybeEmptyLine)
            {
                return Fail(Http1Error.InvalidMethod);
            }

            Started = !maybeEmptyLine;
        }

        if (buffer.Length == maxHeadBytes)
        {
            return Fail(_haveRequestLine ? Http1Error.HeadTooLarge : Http1Error.TargetTooLong);
        }

        return ParseStatus.NeedMore;
    }

    private bool ParseRequestLine(ReadOnlySpan<byte> buffer, ByteRange line)
    {
        Started = true;
        _haveRequestLine = true;
        ReadOnlySpan<byte> text = line.In(buffer);

        // Exactly two spaces: method SP target SP version.
        int first = text.IndexOf((byte)' ');
        int last = text.LastIndexOf((byte)' ');
        ReadOnlySpan<byte> method = first < 0 ? text : text[..first];
        if (!HttpSyntax.IsToken(method))
        {
            return Refuse(Http1Error.InvalidMethod);
        }

        if (last <= first)
        {
            return Refuse(Http1Error.InvalidRequestLine);
        }

        ReadOnlySpan<byte> version = text[(last + 1)..];
        if (version.SequenceEqual("HTTP/1.1"u8))
        {
            MinorVersion = 1;
        }
        else if (version.SequenceEqual("HTTP/1.0"u8))
        {
            MinorVersion = 0;
        }
        else
        {
            bool otherVersion = version.Length == 8 && version.StartsWith("HTTP/"u8)
                && char.IsAsciiDigit((char)version[5]) && version[6] == '.' && char.IsAsciiDigit((char)version[7]);
            return Refuse(otherVersion ? Http1Error.UnsupportedVersion : Http1Error.InvalidRequestLine);
        }

        ReadOnlySpan<byte> target = text[(first + 1)..last];
        if (!HttpSyntax.IsTarget(target))
        {
            return Refuse(Http1Error.InvalidTarget);
        }

        Method = FindMethod(method);
        MethodName = new ByteRange(line.Start, (ushort)first);
        Target = new ByteRange((ushort)(line.Start + first + 1), (ushort)target.Length);
        return ParseTarget(target) || Refuse(Http1Error.InvalidTarget);
    }

    private bool ParseTarget(ReadOnlySpan<byte> target)
    {
        if (Method == HttpMethod.Connect)
        {
            Form = TargetForm.Authority;
            Host = Target;
            return HttpSyntax.IsHost(target) && target[^1] != ']' && target.Contains((byte)':');
        }

        if (target[0] == '/')
        {
            Form = TargetForm.Origin;
            PathAndQuery = Target;
            return true;
        }

        if (target.SequenceEqual("*"u8))
        {
            Form = TargetForm.Asterisk;
            return Method == HttpMethod.Options;
        }

        Form = TargetForm.Absolute;
        int scheme;
        if (StartsWithIgnoreCase(target, "http://"u8))
        {
            scheme = 7;
        }
        else if (StartsWithIgnoreCase(target, "https://"u8))
        {
            scheme = 8;
            TargetIsHttps = true;
        }
        else
        {
            return false;
        }

        ReadOnlySpan<byte> rest = target[scheme..];
        int end = rest.IndexOfAny((byte)'/', (byte)'?');
        end = end < 0 ? rest.Length : end;

        // "http://host?query" has no path. It is refused rather than repaired.
        if (!HttpSyntax.IsHost(rest[..end]) || (end < rest.Length && rest[end] == '?'))
        {
            return false;
        }

        Host = new ByteRange((ushort)(Target.Start + scheme), (ushort)end);
        PathAndQuery = new ByteRange((ushort)(Host.Start + end), (ushort)(rest.Length - end));
        return true;
    }

    private bool ParseHeader(ReadOnlySpan<byte> buffer, ByteRange line)
    {
        ReadOnlySpan<byte> text = line.In(buffer);
        if (text[0] is (byte)' ' or (byte)'\t')
        {
            return Refuse(Http1Error.HeaderLineFolding);
        }

        int colon = text.IndexOf((byte)':');
        if (colon <= 0 || !HttpSyntax.IsToken(text[..colon]))
        {
            // Includes "Name : value". A space there has been used to hide headers from proxies.
            return Refuse(Http1Error.InvalidHeaderName);
        }

        ReadOnlySpan<byte> raw = text[(colon + 1)..];
        if (!HttpSyntax.IsFieldValue(raw))
        {
            return Refuse(Http1Error.InvalidHeaderValue);
        }

        if (_headerCount == _headers.Length)
        {
            return Refuse(Http1Error.TooManyHeaders);
        }

        ReadOnlySpan<byte> leftTrimmed = raw.TrimStart(" \t"u8);
        ReadOnlySpan<byte> value = leftTrimmed.TrimEnd(" \t"u8);
        int valueStart = line.Start + colon + 1 + (raw.Length - leftTrimmed.Length);
        KnownHeader known = KnownHeaders.Find(text[..colon]);
        var field = new HeaderField(
            new ByteRange(line.Start, (ushort)colon), new ByteRange((ushort)valueStart, (ushort)value.Length), known);
        _headers[_headerCount++] = field;
        return known switch
        {
            KnownHeader.Host => OnHost(value),
            KnownHeader.ContentLength => OnContentLength(value),
            KnownHeader.TransferEncoding => OnTransferEncoding(value),
            KnownHeader.Connection => OnConnection(value),
            KnownHeader.Expect => OnExpect(value),
            _ => true,
        };
    }

    private bool OnHost(ReadOnlySpan<byte> value)
    {
        if (_hostIndex >= 0)
        {
            return Refuse(Http1Error.DuplicateHost);
        }

        _hostIndex = _headerCount - 1;
        return HttpSyntax.IsHost(value) || Refuse(Http1Error.InvalidHost);
    }

    private bool OnContentLength(ReadOnlySpan<byte> value)
    {
        // Two equal values are refused too: other software may have used either one.
        if (ContentLength >= 0)
        {
            return Refuse(Http1Error.DuplicateContentLength);
        }

        if (!HttpSyntax.TryParseLength(value, out long length))
        {
            return Refuse(Http1Error.InvalidContentLength);
        }

        ContentLength = length;
        return true;
    }

    private bool OnTransferEncoding(ReadOnlySpan<byte> value)
    {
        if (IsChunked)
        {
            return Refuse(Http1Error.DuplicateTransferEncoding);
        }

        IsChunked = true;
        return Ascii.EqualsIgnoreCase(value, "chunked"u8) || Refuse(Http1Error.UnsupportedTransferEncoding);
    }

    private bool OnConnection(ReadOnlySpan<byte> value)
    {
        foreach (Range part in value.Split((byte)','))
        {
            ReadOnlySpan<byte> option = HttpSyntax.TrimWhitespace(value[part]);
            if (option.IsEmpty)
            {
                // RFC 9110, 5.6.1 requires empty list elements to be ignored.
                continue;
            }

            if (!HttpSyntax.IsToken(option))
            {
                return Refuse(Http1Error.InvalidConnectionHeader);
            }

            _close |= Ascii.EqualsIgnoreCase(option, "close"u8);
            _keepAlive |= Ascii.EqualsIgnoreCase(option, "keep-alive"u8);
            WantsUpgrade |= Ascii.EqualsIgnoreCase(option, "upgrade"u8);
        }

        return true;
    }

    private bool OnExpect(ReadOnlySpan<byte> value)
    {
        if (!Ascii.EqualsIgnoreCase(value, "100-continue"u8))
        {
            return Refuse(Http1Error.UnsupportedExpectation);
        }

        ExpectsContinue = MinorVersion == 1;
        return true;
    }

    /// <summary>Rules that need every header, so the order of the headers makes no difference.</summary>
    private bool Finish(ReadOnlySpan<byte> buffer)
    {
        if (IsChunked)
        {
            if (ContentLength >= 0)
            {
                return Refuse(Http1Error.ContentLengthWithTransferEncoding);
            }

            if (MinorVersion == 0)
            {
                return Refuse(Http1Error.TransferEncodingInHttp10);
            }
        }

        if (_hostIndex < 0)
        {
            return MinorVersion == 0 || Refuse(Http1Error.MissingHost);
        }

        ByteRange header = _headers[_hostIndex].Value;
        if (Form is TargetForm.Absolute or TargetForm.Authority)
        {
            // The target decides, but software in front of the server may have used the header.
            return Ascii.EqualsIgnoreCase(Host.In(buffer), header.In(buffer)) || Refuse(Http1Error.HostMismatch);
        }

        Host = header;
        return true;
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

    private static bool StartsWithIgnoreCase(ReadOnlySpan<byte> value, ReadOnlySpan<byte> prefix) =>
        value.Length >= prefix.Length && Ascii.EqualsIgnoreCase(value[..prefix.Length], prefix);

    // Methods are case-sensitive.
    private static HttpMethod FindMethod(ReadOnlySpan<byte> name) => name.Length switch
    {
        3 when name.SequenceEqual("GET"u8) => HttpMethod.Get,
        3 when name.SequenceEqual("PUT"u8) => HttpMethod.Put,
        4 when name.SequenceEqual("HEAD"u8) => HttpMethod.Head,
        4 when name.SequenceEqual("POST"u8) => HttpMethod.Post,
        5 when name.SequenceEqual("PATCH"u8) => HttpMethod.Patch,
        5 when name.SequenceEqual("TRACE"u8) => HttpMethod.Trace,
        6 when name.SequenceEqual("DELETE"u8) => HttpMethod.Delete,
        7 when name.SequenceEqual("OPTIONS"u8) => HttpMethod.Options,
        7 when name.SequenceEqual("CONNECT"u8) => HttpMethod.Connect,
        _ => HttpMethod.Other,
    };
}
