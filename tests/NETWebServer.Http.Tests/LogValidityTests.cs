using System.Net;
using System.Text;
using NETWebServer.Core;
using NETWebServer.Net;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http.Tests;

public class LogValidityTests
{
    /// <summary>If a request ever loses its buffer, the entry says so and never shows what is there now.</summary>
    [Theory]
    [InlineData(LogEscaping.Text)]
    [InlineData(LogEscaping.Json)]
    public void A_value_from_a_buffer_that_was_given_back_is_marked(LogEscaping escaping)
    {
        var pool = new BufferPool(new MemoryBudget(1 << 24));
        Assert.True(pool.TryRent(BufferSize.Small, out BufferLease lease));
        "/mine"u8.CopyTo(lease.Span);
        var exchange = new LeasedExchange(lease);
        Assert.Equal("10.0.0.1 \"/mine\" 408", Format(exchange, escaping, out bool valid));
        Assert.True(valid);

        lease.Return();
        var others = new List<BufferLease>();
        for (int i = 0; i < 64 && pool.TryRent(BufferSize.Small, out BufferLease other); i++)
        {
            "/theirs"u8.CopyTo(other.Span);
            others.Add(other);
        }

        Assert.Equal("10.0.0.1 \"[invalid]\" 408", Format(exchange, escaping, out valid));
        Assert.False(valid);
        others.ForEach(o => o.Return());
    }

    private static string Format(HttpExchange exchange, LogEscaping escaping, out bool valid)
    {
        LogFormat format = LogFormat.Compile("$remote_addr \"$request_uri\" $status", escaping, out _)!;
        var writer = new ByteWriter(new byte[1024]);
        valid = format.Write(exchange, ref writer, new byte[1024]);
        return Encoding.UTF8.GetString(writer.Written);
    }

    private sealed class LeasedExchange : HttpExchange
    {
        private readonly BufferLease _lease;

        public LeasedExchange(BufferLease lease)
        {
            _lease = lease;
            Client = ClientAddress.From(new IPEndPoint(IPAddress.Parse("10.0.0.1"), 5));
            Status = 408;
        }

        public override ReadOnlySpan<byte> MethodName => "GET"u8;

        public override ReadOnlySpan<byte> RawTarget => _lease.Span[..5];

        public override ReadOnlySpan<byte> Protocol => "HTTP/1.1"u8;

        public override ReadOnlySpan<byte> PathAndQuery => RawTarget;

        public override ReadOnlySpan<byte> Host => default;

        public override bool IsSecure => false;

        public override long RequestContentLength => -1;

        public override bool HasRequestBody => false;

        public override long RequestLength => 0;

        public override bool TryGetHeader(KnownHeader name, out ReadOnlySpan<byte> value)
        {
            value = default;
            return false;
        }

        public override bool TryGetHeader(ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
        {
            value = default;
            return false;
        }

        public override ValueTask<int> ReadBodyAsync(Memory<byte> buffer) => new(0);

        protected override ValueTask SendAsync(ReadOnlyMemory<byte> data) => default;
    }
}
