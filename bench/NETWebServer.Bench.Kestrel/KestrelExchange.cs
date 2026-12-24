using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Primitives;
using NETWebServer.Http;
using NETWebServer.Net;
using NETWebServer.Protocols.Http1;
using HttpMethod = NETWebServer.Protocols.Http1.HttpMethod;

namespace NETWebServer.Bench.Kestrel;

/// <summary>
/// A Kestrel request behind this project's pipeline. Kestrel gives strings and the pipeline wants
/// bytes, so the values that every request needs are encoded once, into a reused buffer.
/// </summary>
internal sealed class KestrelExchange : HttpExchange
{
    private byte[] _text = new byte[1024];
    private int _used;
    private Range _method;
    private Range _target;
    private Range _host;
    private IFeatureCollection _features = null!;
    private IHttpRequestFeature _request = null!;
    private IHttpResponseFeature _response = null!;
    private PipeWriter? _writer;
    private PipeReader? _reader;
    private long _received;
    private bool _bodyDone;

    public override ReadOnlySpan<byte> MethodName => _text.AsSpan(_method);

    public override ReadOnlySpan<byte> RawTarget => _text.AsSpan(_target);

    public override ReadOnlySpan<byte> PathAndQuery => _text.AsSpan(_target);

    public override ReadOnlySpan<byte> Host => _text.AsSpan(_host);

    public override ReadOnlySpan<byte> Protocol => _request.Protocol == "HTTP/1.0" ? "HTTP/1.0"u8 : "HTTP/1.1"u8;

    public override bool IsSecure => false;

    public override long RequestContentLength => _request.Headers.ContentLength ?? -1;

    public override bool HasRequestBody => RequestContentLength > 0 || _request.Headers.TransferEncoding.Count > 0;

    public override long RequestLength => _received;

    public void Begin(IFeatureCollection features)
    {
        Begin();
        _features = features;
        _request = features.GetRequiredFeature<IHttpRequestFeature>();
        _response = features.GetRequiredFeature<IHttpResponseFeature>();
        _writer = null;
        _reader = null;
        _received = 0;
        _bodyDone = false;
        _used = 0;
        Method = _request.Method switch
        {
            "GET" => HttpMethod.Get,
            "HEAD" => HttpMethod.Head,
            "POST" => HttpMethod.Post,
            "CONNECT" => HttpMethod.Connect,
            _ => HttpMethod.Other,
        };
        _method = Keep(_request.Method);
        _target = Keep(_request.RawTarget);
        ReadOnlySpan<char> host = _request.Headers.Host.ToString();
        int colon = host.LastIndexOf(':');
        _host = Keep(colon < 0 || host[^1] == ']' ? host : host[..colon]);
        if (features.Get<IHttpConnectionFeature>() is { RemoteIpAddress: { } remote, LocalIpAddress: { } local } connection)
        {
            Client = ClientAddress.From(new System.Net.IPEndPoint(remote, connection.RemotePort));
            Local = ClientAddress.From(new System.Net.IPEndPoint(local, connection.LocalPort));
        }
    }

    /// <summary>Drops every reference, so that a pooled object keeps nothing alive.</summary>
    public void Release()
    {
        _features = null!;
        _request = null!;
        _response = null!;
        _writer = null;
        _reader = null;
        ClearResponseIfPossible();
        TrimBuffers();
    }

    public override bool TryGetHeader(KnownHeader name, out ReadOnlySpan<byte> value) =>
        throw new NotSupportedException("The benchmark handlers do not read headers.");

    public override bool TryGetHeader(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        bool found = _request.Headers.TryGetValue(Encoding.ASCII.GetString(name), out StringValues values);
        value = found ? _text.AsSpan(Keep(values.ToString())) : default;
        return found;
    }

    public override async ValueTask<int> ReadBodyAsync(Memory<byte> buffer)
    {
        if (_bodyDone)
        {
            return 0;
        }

        _reader ??= _features.GetRequiredFeature<IRequestBodyPipeFeature>().Reader;
        ReadResult result = await _reader.ReadAsync().ConfigureAwait(false);
        ReadOnlySequence<byte> data = result.Buffer.Slice(0, Math.Min(buffer.Length, result.Buffer.Length));
        int count = (int)data.Length;
        data.CopyTo(buffer.Span);
        _bodyDone = result.IsCompleted && count == result.Buffer.Length;
        _reader.AdvanceTo(data.End);
        _received += count;
        return count;
    }

    protected override async ValueTask SendAsync(ReadOnlyMemory<byte> data)
    {
        Start();
        FlushResult result = await _writer!.WriteAsync(data).ConfigureAwait(false);
        if (result.IsCompleted)
        {
            throw new HttpFailure(499, "the client is gone");
        }

        BodyBytesSent += data.Length;
    }

    /// <summary>Sends what the pipeline left to send.</summary>
    public Task CompleteAsync()
    {
        if (HasStarted)
        {
            return Task.CompletedTask;
        }

        ContentLength ??= Body.Length;
        Start();
        if (!ResponseHasBody || Body.IsEmpty)
        {
            return Task.CompletedTask;
        }

        BodyBytesSent += Body.Length;
        ValueTask<FlushResult> write = _writer!.WriteAsync(Body);
        if (!write.IsCompletedSuccessfully)
        {
            return write.AsTask();
        }

        _ = write.Result;
        return Task.CompletedTask;
    }

    private void Start()
    {
        if (HasStarted)
        {
            return;
        }

        HasStarted = true;
        _response.StatusCode = Status;
        IHeaderDictionary headers = _response.Headers;
        if (!ContentType.IsEmpty)
        {
            headers.ContentType = ContentType.Span.SequenceEqual("text/plain"u8) ? "text/plain" : Encoding.ASCII.GetString(ContentType.Span);
        }

        headers.ContentLength = ContentLength;
        ReadOnlySpan<byte> added = ResponseHeaders;
        while (!added.IsEmpty)
        {
            int end = added.IndexOf("\r\n"u8);
            int colon = added.IndexOf((byte)':');
            headers.Append(Encoding.ASCII.GetString(added[..colon]), Encoding.Latin1.GetString(added[(colon + 2)..end]));
            added = added[(end + 2)..];
        }

        _writer = _features.GetRequiredFeature<IHttpResponseBodyFeature>().Writer;
    }

    private Range Keep(ReadOnlySpan<char> text)
    {
        int needed = _used + Encoding.UTF8.GetMaxByteCount(text.Length);
        if (needed > _text.Length)
        {
            Array.Resize(ref _text, needed * 2);
        }

        int start = _used;
        _used += Encoding.UTF8.GetBytes(text, _text.AsSpan(start));
        return start.._used;
    }

    private void ClearResponseIfPossible()
    {
        if (!HasStarted)
        {
            ClearResponse();
        }
    }
}
