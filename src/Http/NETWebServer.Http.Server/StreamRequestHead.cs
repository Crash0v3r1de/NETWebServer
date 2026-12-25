using System.Text;
using NETWebServer.Core;
using NETWebServer.Protocols.Http1;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Http.Server;

/// <summary>What is wrong with a header block.</summary>
internal enum HeadProblem
{
    None,

    /// <summary>It breaks the rules of HTTP/2 or HTTP/3. The stream is reset.</summary>
    Malformed,

    /// <summary>It is well formed, but has too many or too large headers. The answer is 431.</summary>
    TooLarge,

    /// <summary>The answer is 503.</summary>
    NoMemory,
}

/// <summary>
/// The headers of one HTTP/2 or HTTP/3 request, copied out of the header block. The same rules apply as for
/// HTTP/1.1, because the request may be passed on in that form.
/// </summary>
internal sealed class StreamRequestHead(int maxHeaders) : IHeaderSink
{
    private readonly HeaderField[] _fields = new HeaderField[maxHeaders + 1];
    private BufferPool _buffers = null!;
    private BufferLease _lease;
    private int _length;
    private int _size;
    private int _maxBytes;
    private int _count;
    private bool _regular;
    private ByteRange _scheme;
    private ByteRange _authority;
    private bool _hasPath;
    private int _host;
    private int _firstCookie;
    private int _cookies;

    public HeadProblem Problem { get; private set; }

    /// <summary>What exactly is wrong, for the error log.</summary>
    public string Reason { get; private set; } = "";

    public ReadOnlySpan<byte> Bytes => _length == 0 ? default : _lease.Span[.._length];

    public ReadOnlySpan<HeaderField> Fields => _fields.AsSpan(0, _count);

    public HttpMethod Method { get; private set; }

    public ByteRange MethodName { get; private set; }

    public ByteRange Path { get; private set; }

    /// <summary>The host with its port, from the pseudo header or the header, which must agree.</summary>
    public ByteRange Host { get; private set; }

    public long ContentLength { get; private set; }

    public bool ExpectsContinue { get; private set; }

    /// <summary>The size of the headers before compression, as RFC 9113 and RFC 9114 count it but without the 32 bytes for each.</summary>
    public int Size => _size;

    public void Begin(BufferPool buffers, int maxBytes)
    {
        _buffers = buffers;
        _maxBytes = maxBytes;
        _length = 0;
        _size = 0;
        _count = 0;
        _regular = false;
        _hasPath = false;
        _scheme = default;
        _authority = default;
        _host = -1;
        _firstCookie = -1;
        _cookies = 0;
        MethodName = default;
        Method = HttpMethod.Other;
        Path = default;
        Host = default;
        ContentLength = -1;
        ExpectsContinue = false;
        Problem = HeadProblem.None;
        Reason = "";
    }

    public void Release()
    {
        _lease.Return();
        _lease = default;
        _length = 0;
        _count = 0;
    }

    public void OnHeader(scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value)
    {
        // The rest must be read for the table of the connection, but nothing of it is kept.
        if (Problem != HeadProblem.None)
        {
            return;
        }

        _size += name.Length + value.Length;
        if (_size > _maxBytes)
        {
            Refuse(HeadProblem.TooLarge, "the headers are too large");
        }
        else if (name[0] == ':')
        {
            OnPseudoHeader(name, value);
        }
        else
        {
            _regular = true;
            OnRegularHeader(name, value);
        }
    }

    /// <summary>Checks the rules that need every header.</summary>
    public void Finish()
    {
        if (Problem != HeadProblem.None)
        {
            return;
        }

        if (MethodName.Length == 0)
        {
            Malformed("there is no method");
            return;
        }

        if (Method == HttpMethod.Connect)
        {
            if (_hasPath || _scheme.Length > 0 || _authority.Length == 0)
            {
                Malformed("a CONNECT request has only a method and an authority");
                return;
            }
        }
        else if (!_hasPath || _scheme.Length == 0)
        {
            Malformed("the path or the scheme is missing");
            return;
        }

        if (_cookies > 1)
        {
            JoinCookies();
        }

        if (_host >= 0)
        {
            Host = _fields[_host].Value;
            if (_authority.Length > 0 && !Ascii.EqualsIgnoreCase(_authority.In(Bytes), Host.In(Bytes)))
            {
                Malformed("the authority and the Host header differ");
            }
        }
        else if (_authority.Length > 0)
        {
            Host = _authority;
            if (Append("host"u8, out ByteRange name))
            {
                _fields[_count++] = new HeaderField(name, _authority, KnownHeader.Host);
            }
        }
        else
        {
            Malformed("there is no host");
        }
    }

    public bool TryGet(KnownHeader name, out ReadOnlySpan<byte> value)
    {
        foreach (ref readonly HeaderField field in Fields)
        {
            if (field.Known == name)
            {
                value = field.Value.In(Bytes);
                return true;
            }
        }

        value = default;
        return false;
    }

    public bool TryGet(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        foreach (ref readonly HeaderField field in Fields)
        {
            if (field.Name.Length == name.Length && Ascii.EqualsIgnoreCase(field.Name.In(Bytes), name))
            {
                value = field.Value.In(Bytes);
                return true;
            }
        }

        value = default;
        return false;
    }

    private void OnPseudoHeader(scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value)
    {
        if (_regular)
        {
            Malformed("a pseudo header comes after other headers");
        }
        else if (name.SequenceEqual(":method"u8))
        {
            if (MethodName.Length > 0 || !HttpSyntax.IsToken(value))
            {
                Malformed("the method is not valid");
            }
            else if (Append(value, out ByteRange range))
            {
                MethodName = range;
                Method = Http1RequestParser.FindMethod(value);
            }
        }
        else if (name.SequenceEqual(":scheme"u8))
        {
            // A load balancer in front may have removed TLS, so either value can be right.
            if (_scheme.Length > 0 || !(Ascii.EqualsIgnoreCase(value, "https"u8) || Ascii.EqualsIgnoreCase(value, "http"u8)))
            {
                Malformed("the scheme is not valid");
            }
            else if (Append(value, out ByteRange range))
            {
                _scheme = range;
            }
        }
        else if (name.SequenceEqual(":path"u8))
        {
            if (_hasPath || !HttpSyntax.IsTarget(value) || (value[0] != '/' && !(value.SequenceEqual("*"u8) && Method == HttpMethod.Options)))
            {
                Malformed("the path is not valid");
            }
            else if (Append(value, out ByteRange range))
            {
                _hasPath = true;
                Path = range;
            }
        }
        else if (name.SequenceEqual(":authority"u8))
        {
            if (_authority.Length > 0 || !HttpSyntax.IsHost(value))
            {
                Malformed("the authority is not valid");
            }
            else if (Append(value, out ByteRange range))
            {
                _authority = range;
            }
        }
        else
        {
            Malformed("unknown pseudo header");
        }
    }

    private void OnRegularHeader(scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value)
    {
        if (!HeaderRules.IsValid(name, value))
        {
            Malformed("a header is not valid");
            return;
        }

        KnownHeader known = KnownHeaders.Find(name);
        switch (known)
        {
            case KnownHeader.Connection or KnownHeader.TransferEncoding or KnownHeader.Upgrade:
                Malformed("a header is only for HTTP/1.1");
                return;

            case KnownHeader.Host when _host >= 0 || !HttpSyntax.IsHost(value):
                Malformed("the Host header is not valid");
                return;

            case KnownHeader.Host:
                _host = _count;
                break;

            case KnownHeader.ContentLength:
                if (ContentLength >= 0 || !HttpSyntax.TryParseLength(value, out long length))
                {
                    Malformed("the Content-Length header is not valid");
                    return;
                }

                ContentLength = length;
                break;

            case KnownHeader.Expect:
                if (!Ascii.EqualsIgnoreCase(value, "100-continue"u8))
                {
                    Malformed("the Expect header is not valid");
                    return;
                }

                ExpectsContinue = true;
                break;

            case KnownHeader.Cookie:
                _cookies++;
                _firstCookie = _firstCookie < 0 ? _count : _firstCookie;
                break;

            default:
                if (HeaderRules.IsForbidden(name, value))
                {
                    Malformed("a header is only for HTTP/1.1");
                    return;
                }

                break;
        }

        // One place is kept free for the Host header that Finish may add.
        if (_count == _fields.Length - 1)
        {
            Refuse(HeadProblem.TooLarge, "there are too many headers");
        }
        else if (Append(name, out ByteRange nameRange) && Append(value, out ByteRange valueRange))
        {
            _fields[_count++] = new HeaderField(nameRange, valueRange, known);
        }
    }

    /// <summary>Clients may split the cookies into many lines. HTTP/1.1 servers and applications expect one.</summary>
    private void JoinCookies()
    {
        int start = _length;
        int kept = _firstCookie + 1;
        for (int i = _firstCookie; i < _count; i++)
        {
            HeaderField field = _fields[i];
            if (field.Known != KnownHeader.Cookie)
            {
                _fields[kept++] = field;
                continue;
            }

            if ((i > _firstCookie && !Append("; "u8, out _)) || !AppendKept(field.Value))
            {
                return;
            }
        }

        _count = kept;
        _host = -1;
        for (int i = 0; i < _count; i++)
        {
            _host = _fields[i].Known == KnownHeader.Host ? i : _host;
        }

        _fields[_firstCookie] = new HeaderField(
            _fields[_firstCookie].Name, new ByteRange((ushort)start, (ushort)(_length - start)), KnownHeader.Cookie);
    }

    private bool AppendKept(ByteRange range)
    {
        if (!EnsureFree(range.Length))
        {
            return false;
        }

        range.In(_lease.Span).CopyTo(_lease.Span[_length..]);
        _length += range.Length;
        return true;
    }

    private bool Append(scoped ReadOnlySpan<byte> value, out ByteRange range)
    {
        range = new ByteRange((ushort)_length, (ushort)value.Length);
        if (!EnsureFree(value.Length))
        {
            return false;
        }

        value.CopyTo(_lease.Span[_length..]);
        _length += value.Length;
        return true;
    }

    private bool EnsureFree(int bytes)
    {
        int needed = _length + bytes;
        if (needed <= _lease.Length)
        {
            return true;
        }

        if (needed > BufferPool.LargeBytes)
        {
            return Refuse(HeadProblem.TooLarge, "the headers are too large");
        }

        BufferSize size = needed <= BufferPool.SmallBytes ? BufferSize.Small : needed <= BufferPool.MediumBytes ? BufferSize.Medium : BufferSize.Large;
        if (!_buffers.TryRent(size, out BufferLease larger))
        {
            return Refuse(HeadProblem.NoMemory, "the memory budget is used up");
        }

        if (_length > 0)
        {
            _lease.Span[.._length].CopyTo(larger.Span);
        }

        _lease.Return();
        _lease = larger;
        return true;
    }

    private void Malformed(string reason) => Refuse(HeadProblem.Malformed, reason);

    private bool Refuse(HeadProblem problem, string reason)
    {
        Problem = problem;
        Reason = reason;
        return false;
    }
}

/// <summary>Reads a block that nobody needs, or the trailers of a request, which are checked and dropped.</summary>
internal struct TrailerCheck : IHeaderSink
{
    public bool IsMalformed { get; private set; }

    public void OnHeader(scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value) =>
        IsMalformed |= name[0] == ':' || !HeaderRules.IsValid(name, value) || HeaderRules.IsForbidden(name, value);
}

/// <summary>Rules of RFC 9113, section 8.2, and RFC 9114, section 4.2, for headers in either direction.</summary>
internal static class HeaderRules
{
    public static bool IsValid(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value) =>
        HttpSyntax.IsToken(name) && !name.ContainsAnyInRange((byte)'A', (byte)'Z') && HttpSyntax.IsFieldValue(value)
        && (value.IsEmpty || !(value[0] is (byte)' ' or (byte)'\t' || value[^1] is (byte)' ' or (byte)'\t'));

    /// <summary>Headers about one HTTP/1.1 connection have no meaning here, and could confuse a server behind.</summary>
    public static bool IsForbidden(ReadOnlySpan<byte> name, ReadOnlySpan<byte> value) => name.Length switch
    {
        2 => Ascii.EqualsIgnoreCase(name, "te"u8) && !Ascii.EqualsIgnoreCase(value, "trailers"u8),
        7 => Ascii.EqualsIgnoreCase(name, "upgrade"u8),
        10 => Ascii.EqualsIgnoreCase(name, "connection"u8) || Ascii.EqualsIgnoreCase(name, "keep-alive"u8),
        16 => Ascii.EqualsIgnoreCase(name, "proxy-connection"u8),
        17 => Ascii.EqualsIgnoreCase(name, "transfer-encoding"u8),
        _ => false,
    };
}
