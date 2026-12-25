using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http;

/// <summary>What a <see cref="SubRequest"/> takes from the client's request.</summary>
public enum SubRequestKind
{
    /// <summary>A question about the client's request, asked with GET and without its body. The client waits for it.</summary>
    Question,

    /// <summary>A copy of the client's request. It may outlive that one.</summary>
    Copy,

    /// <summary>Something the server needs for itself. Nothing about the client is in it. It may outlive the client's request.</summary>
    Own,
}

/// <summary>
/// A request that the server makes to one of its own locations, as nginx's subrequests. It runs
/// through the same handlers, but its response goes to the feature that asked and not to a client.
/// </summary>
public sealed class SubRequest : HttpExchange, IDisposable
{
    /// <summary>How much of a response is read if nobody wants it. Then the connection to the other server can be used again.</summary>
    private const long MaxUnwanted = 1024 * 1024;

    private readonly HttpExchange? _parent;
    private readonly byte[] _head;
    private readonly HeaderField[] _fields;
    private readonly ByteRange _clientMethod;
    private readonly ByteRange _target;
    private readonly ByteRange _host;
    private readonly bool _isSecure;
    private readonly bool _isCopy;
    private readonly ReadOnlyMemory<byte> _body;
    private readonly int _maxResponse;
    private readonly MemoryStream? _response;
    private int _bodyRead;
    private bool _isDisposed;

    /// <param name="parent">The request that causes this one.</param>
    /// <param name="kind">What to take from it.</param>
    /// <param name="path">The decoded path of the location to ask.</param>
    /// <param name="query">The query, which must stay unchanged.</param>
    /// <param name="body">The body for a <see cref="SubRequestKind.Copy"/>. It must stay unchanged until this is disposed.</param>
    /// <param name="maxResponse">How long a response may be that is kept for <see cref="ResponseBody"/>, or zero to drop it.</param>
    public SubRequest(
        HttpExchange parent, SubRequestKind kind, ReadOnlySpan<byte> path, ReadOnlyMemory<byte> query, ReadOnlyMemory<byte> body = default, int maxResponse = 0)
    {
        ArgumentNullException.ThrowIfNull(parent);
        Begin();
        Services = parent.Services;
        Server = parent.Server;
        _body = body;
        _isCopy = kind == SubRequestKind.Copy;
        _maxResponse = maxResponse;
        _response = maxResponse > 0 ? new MemoryStream() : null;
        Method = _isCopy ? parent.Method : HttpMethod.Get;

        var fields = new List<HeaderField>();
        int size = 0;
        if (kind != SubRequestKind.Own)
        {
            size = parent.MethodName.Length + parent.RawTarget.Length + parent.Host.Length;
            for (int i = 0; i < parent.RequestHeaderCount; i++)
            {
                RequestHeader header = parent.GetRequestHeader(i);
                size += header.Name.Length + header.Value.Length;
            }
        }

        _head = new byte[size];
        int used = 0;
        if (kind != SubRequestKind.Own)
        {
            ContinueFrom(parent);
            _isSecure = parent.IsSecure;
            _clientMethod = Copy(parent.ClientMethodName);
            _target = Copy(parent.RawTarget);
            _host = Copy(parent.Host);
            for (int i = 0; i < parent.RequestHeaderCount; i++)
            {
                RequestHeader header = parent.GetRequestHeader(i);
                if (!IsAboutThatRequest(header.Known, _isCopy) && !parent.IsConnectionHeader(header.Name))
                {
                    fields.Add(new HeaderField(Copy(header.Name), Copy(header.Value), header.Known));
                }
            }
        }

        _fields = [.. fields];
        if (kind == SubRequestKind.Question)
        {
            _parent = parent;
            Tls = parent.Tls;
        }
        else
        {
            Server.Usage.Enter();
        }

        // Limits have counted the client's request already.
        RateLimit = LimitStatus.Passed;
        ConnectionLimit = LimitStatus.Passed;
        Steps = RequestSteps.LateRateLimit | RequestSteps.LateConnectionLimit | RequestSteps.Quota | RequestSteps.Mirror;
        Rewrite(path, query);

        ByteRange Copy(ReadOnlySpan<byte> value)
        {
            value.CopyTo(_head.AsSpan(used));
            used += value.Length;
            return new ByteRange(checked((ushort)(used - value.Length)), checked((ushort)value.Length));
        }
    }

    public override bool IsSubRequest => true;

    /// <summary>The body of a complete response, if it was asked for.</summary>
    public ReadOnlyMemory<byte> ResponseBody =>
        _response is null ? default : _response.Length > 0 ? _response.GetBuffer().AsMemory(0, (int)_response.Length) : Body;

    public override ReadOnlySpan<byte> MethodName => _isCopy ? ClientMethodName : "GET"u8;

    public override ReadOnlySpan<byte> ClientMethodName => _clientMethod.Length == 0 ? "GET"u8 : _clientMethod.In(_head);

    public override ReadOnlySpan<byte> RawTarget => _target.In(_head);

    public override ReadOnlySpan<byte> Protocol => "HTTP/1.1"u8;

    /// <summary>Never used for the path, because that is always given.</summary>
    public override ReadOnlySpan<byte> PathAndQuery => "/"u8;

    public override ReadOnlySpan<byte> Host => _host.In(_head);

    public override bool IsSecure => _isSecure;

    public override long RequestContentLength => _body.IsEmpty ? -1 : _body.Length;

    public override bool HasRequestBody => !_body.IsEmpty;

    public override long RequestLength => _head.Length + _body.Length;

    public override int RequestHeaderCount => _fields.Length;

    public override bool IsClientGone => _parent is { IsClientGone: true };

    /// <summary>Runs the request. The result is false if there is no complete response.</summary>
    public async ValueTask<bool> RunAsync()
    {
        try
        {
            bool complete = await Services.SubRequests.RunSubRequestAsync(this).ConfigureAwait(false) && Status != 0;
            if (complete && _response is not null && !HasStarted && Body.Length > _maxResponse)
            {
                return false;
            }

            return complete;
        }
        catch (HttpFailure)
        {
            return false;
        }
    }

    public override RequestHeader GetRequestHeader(int index)
    {
        HeaderField field = _fields[index];
        return new RequestHeader(field.Name.In(_head), field.Value.In(_head), field.Known);
    }

    public override bool TryGetHeader(KnownHeader name, out ReadOnlySpan<byte> value)
    {
        foreach (HeaderField field in _fields)
        {
            if (field.Known == name)
            {
                value = field.Value.In(_head);
                return true;
            }
        }

        value = default;
        return false;
    }

    public override bool TryGetHeader(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        foreach (HeaderField field in _fields)
        {
            if (System.Text.Ascii.EqualsIgnoreCase(field.Name.In(_head), name))
            {
                value = field.Value.In(_head);
                return true;
            }
        }

        value = default;
        return false;
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        RunCleanups();
        _response?.Dispose();
        if (_parent is null)
        {
            Server.Usage.Leave();
        }
    }

    protected override ValueTask<int> ReadBodyCoreAsync(Memory<byte> buffer)
    {
        int count = Math.Min(buffer.Length, _body.Length - _bodyRead);
        _body.Slice(_bodyRead, count).CopyTo(buffer);
        _bodyRead += count;
        return new ValueTask<int>(count);
    }

    protected override ValueTask SendAsync(ReadOnlyMemory<byte> data)
    {
        HasStarted = true;
        BodyBytesSent += data.Length;
        if (BodyBytesSent > (_response is null ? MaxUnwanted : _maxResponse))
        {
            throw new HttpFailure(502, "the answer to a question of the server is too long");
        }

        _response?.Write(data.Span);
        return ValueTask.CompletedTask;
    }

    /// <summary>Headers that say something about the body or connection of the client's request, or ask for only a part or a newer response.</summary>
    private static bool IsAboutThatRequest(KnownHeader header, bool isCopy) => header switch
    {
        KnownHeader.ContentLength or KnownHeader.TransferEncoding or KnownHeader.Connection or KnownHeader.Expect or KnownHeader.Upgrade => true,
        KnownHeader.IfModifiedSince or KnownHeader.IfNoneMatch or KnownHeader.IfMatch or KnownHeader.IfUnmodifiedSince
            or KnownHeader.Range or KnownHeader.IfRange or KnownHeader.AcceptEncoding => !isCopy,
        _ => false,
    };
}
