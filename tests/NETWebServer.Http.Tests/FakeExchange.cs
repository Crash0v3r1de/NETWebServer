using System.Text;
using NETWebServer.Core;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http.Tests;

/// <summary>A request without a connection.</summary>
internal sealed class FakeExchange : HttpExchange
{
    private readonly byte[] _target;
    private readonly Dictionary<string, byte[]> _headers = new(StringComparer.OrdinalIgnoreCase);

    private FakeExchange(string target)
    {
        _target = Encoding.Latin1.GetBytes(target);
        Begin();
        Method = Protocols.Http1.HttpMethod.Get;
        var budget = new MemoryBudget(1 << 24);
        Services = new HttpServices(new BufferPool(budget), budget, new Logging.ErrorLog(null, Logging.LogLevel.Critical));
    }

    public static FakeExchange For(string target, params (string Name, string Value)[] headers)
    {
        var exchange = new FakeExchange(target);
        foreach ((string name, string value) in headers)
        {
            exchange._headers[name] = Encoding.Latin1.GetBytes(value);
        }

        Assert.True(exchange.NormalizePath());
        return exchange;
    }

    public string ResponseHead => Encoding.Latin1.GetString(ResponseHeaders);

    public override ReadOnlySpan<byte> MethodName => "GET"u8;

    public override ReadOnlySpan<byte> RawTarget => _target;

    public override ReadOnlySpan<byte> Protocol => "HTTP/1.1"u8;

    public override ReadOnlySpan<byte> PathAndQuery => _target;

    public override ReadOnlySpan<byte> Host => "example.com"u8;

    public override bool IsSecure => false;

    public override long RequestContentLength => -1;

    public override bool HasRequestBody => false;

    public override long RequestLength => 0;

    public override bool TryGetHeader(KnownHeader name, out ReadOnlySpan<byte> value)
    {
        foreach ((string key, byte[] found) in _headers)
        {
            if (KnownHeaders.Find(Encoding.ASCII.GetBytes(key)) == name)
            {
                value = found;
                return true;
            }
        }

        value = default;
        return false;
    }

    public override bool TryGetHeader(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        bool ok = _headers.TryGetValue(Encoding.ASCII.GetString(name), out byte[]? found);
        value = found;
        return ok;
    }

    public override ValueTask<int> ReadBodyAsync(Memory<byte> buffer) => new(0);

    protected override ValueTask SendAsync(ReadOnlyMemory<byte> data) => default;
}
