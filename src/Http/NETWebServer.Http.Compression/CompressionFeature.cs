using System.IO.Compression;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http.Compression;

/// <summary>Compresses response bodies with gzip or Brotli.</summary>
public sealed class CompressionFeature : IHttpFeature
{
    private static readonly string[] All = ["http", "server", "location"];

    public IReadOnlyList<DirectiveSpec> Directives { get; } =
    [
        new("gzip", All, 1, 1, c => Of(c).Gzip = c.Flag(0)),
        new("gzip_comp_level", All, 1, 1, c => Of(c).GzipLevel = (int)c.Number(0, 1, 9)),
        new("gzip_min_length", All, 1, 1, c => Of(c).MinLength = c.Size(0)),
        new("gzip_types", All, 1, 256, SetTypes),
        new("brotli", All, 1, 1, c => Of(c).Brotli = c.Flag(0)),
        new("brotli_comp_level", All, 1, 1, c => Of(c).BrotliLevel = (int)c.Number(0, 0, 11)),
    ];

    public void Inherit(ConfigScope root) => root.Inherit<CompressionSettings>();

    public void AddHandlers(ConfigScope server, ConfigScope location, HandlerSet handlers)
    {
        ArgumentNullException.ThrowIfNull(location);
        ArgumentNullException.ThrowIfNull(handlers);
        CompressionSettings settings = location.Get<CompressionSettings>();
        if (settings.Gzip == true || settings.Brotli == true)
        {
            handlers.AddFilter(FilterOrder.Compression, new CompressionFilter(settings));
        }
    }

    private static CompressionSettings Of(DirectiveContext c) => c.Scope.Get<CompressionSettings>();

    private static void SetTypes(DirectiveContext c) =>
        Of(c).Types = [.. c.Directive.Args.Select(a => Encoding.UTF8.GetBytes(a.Value.ToLowerInvariant())), "text/html"u8.ToArray()];
}

internal sealed class CompressionSettings : IConfigSettings
{
    public bool? Gzip { get; set; }

    public bool? Brotli { get; set; }

    public int? GzipLevel { get; set; }

    public int? BrotliLevel { get; set; }

    public long? MinLength { get; set; }

    /// <summary>The media types to compress, or <c>*</c>.</summary>
    public byte[][]? Types { get; set; }

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (CompressionSettings?)outer;
        Gzip ??= from?.Gzip ?? false;
        Brotli ??= from?.Brotli ?? false;
        GzipLevel ??= from?.GzipLevel ?? 1;
        BrotliLevel ??= from?.BrotliLevel ?? 4;

        // nginx starts at 20 bytes, where the result is larger than the original.
        MinLength ??= from?.MinLength ?? 256;
        Types ??= from?.Types ?? ["text/html"u8.ToArray()];
    }
}

internal sealed class CompressionFilter(CompressionSettings settings) : IHeadFilter
{
    public void OnHead(HttpExchange exchange)
    {
        if (exchange.Status is not (200 or 403 or 404)
            || exchange.ContentLength < settings.MinLength
            || (exchange.ContentLength is null && !exchange.Body.IsEmpty && exchange.Body.Length < settings.MinLength)
            || !IsWantedType(exchange.ContentType.Span)
            || exchange.TryGetResponseHeader("Content-Encoding"u8, out _)
            || (exchange.TryGetResponseHeader("Cache-Control"u8, out ReadOnlySpan<byte> control) && control.IndexOf("no-transform"u8) >= 0))
        {
            return;
        }

        // Also for a client that does not want compression: caches must keep both forms apart.
        if (!exchange.TryGetResponseHeader("Vary"u8, out _))
        {
            exchange.AddHeader("Vary"u8, "Accept-Encoding"u8);
        }

        AcceptedEncodings accepted = AcceptedEncodings.Of(exchange);
        bool brotli = settings.Brotli == true && accepted.Brotli;
        if (!brotli && !(settings.Gzip == true && accepted.Gzip))
        {
            return;
        }

        if (exchange.ResponseHasBody)
        {
            int memory = brotli ? BrotliBodyEncoder.MemoryBytes : GzipBodyEncoder.MemoryBytes;
            MemoryBudget budget = exchange.Services.Budget;
            if (budget.Pressure != MemoryPressure.Normal || !budget.TryCharge(MemoryUse.Compression, memory))
            {
                return;
            }

            exchange.Encoder = brotli
                ? new BrotliBodyEncoder(budget, settings.BrotliLevel!.Value)
                : new GzipBodyEncoder(budget, settings.GzipLevel!.Value);
        }

        exchange.ContentLength = null;
        exchange.IsLengthUnknown = true;
        exchange.AddHeader("Content-Encoding"u8, brotli ? "br"u8 : "gzip"u8);
        exchange.RemoveHeader("Accept-Ranges"u8);
        if (exchange.TryGetResponseHeader("ETag"u8, out ReadOnlySpan<byte> tag) && !tag.StartsWith("W/"u8))
        {
            // The compressed bytes differ from those the tag was made for.
            byte[] weak = [.. "W/"u8, .. tag];
            exchange.RemoveHeader("ETag"u8);
            exchange.AddHeader("ETag"u8, weak);
        }
    }

    private bool IsWantedType(ReadOnlySpan<byte> type)
    {
        int end = type.IndexOf((byte)';');
        type = HttpSyntax.TrimWhitespace(end < 0 ? type : type[..end]);
        foreach (byte[] wanted in settings.Types!)
        {
            if (Ascii.EqualsIgnoreCase(type, wanted) || wanted.AsSpan().SequenceEqual("*"u8))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Collects what a compression stream writes, in one array that is used again for every piece.</summary>
internal sealed class OutputBuffer : Stream
{
    private byte[] _data = new byte[4096];
    private int _length;

    public ReadOnlyMemory<byte> Taken => _data.AsMemory(0, _length);

    public void Clear() => _length = 0;

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (_data.Length - _length < buffer.Length)
        {
            Array.Resize(ref _data, Math.Max(_data.Length * 2, _length + buffer.Length));
        }

        buffer.CopyTo(_data.AsSpan(_length));
        _length += buffer.Length;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => _length;

    public override long Position { get => _length; set => throw new NotSupportedException(); }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();
}

internal sealed class GzipBodyEncoder : IBodyEncoder
{
    /// <summary>What zlib needs for its window and tables, rounded up.</summary>
    public const int MemoryBytes = 300 * 1024;

    private readonly OutputBuffer _output = new();
    private readonly GZipStream _stream;
    private readonly MemoryBudget _budget;
    private bool _disposed;

    public GzipBodyEncoder(MemoryBudget budget, int level)
    {
        _budget = budget;
        _stream = new GZipStream(_output, new ZLibCompressionOptions { CompressionLevel = level }, leaveOpen: true);
    }

    public ReadOnlyMemory<byte> Encode(ReadOnlyMemory<byte> data, bool last)
    {
        _output.Clear();
        _stream.Write(data.Span);
        if (last)
        {
            _stream.Dispose();
        }

        return _output.Taken;
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _stream.Dispose();
            _budget.Release(MemoryUse.Compression, MemoryBytes);
        }
    }
}

internal sealed class BrotliBodyEncoder : IBodyEncoder
{
    /// <summary>For the window chosen below, rounded up.</summary>
    public const int MemoryBytes = 1536 * 1024;

    /// <summary>512 KB. The default of 4 MB would let a few hundred clients use up the memory.</summary>
    private const int WindowBits = 19;

    private readonly MemoryBudget _budget;
    private BrotliEncoder _encoder;
    private byte[] _output = new byte[4096];
    private bool _disposed;

    public BrotliBodyEncoder(MemoryBudget budget, int level)
    {
        _budget = budget;
        _encoder = new BrotliEncoder(level, WindowBits);
    }

    public ReadOnlyMemory<byte> Encode(ReadOnlyMemory<byte> data, bool last)
    {
        int length = 0;
        ReadOnlySpan<byte> rest = data.Span;
        while (true)
        {
            var status = _encoder.Compress(rest, _output.AsSpan(length), out int consumed, out int written, last);
            rest = rest[consumed..];
            length += written;
            if (status == System.Buffers.OperationStatus.Done && rest.IsEmpty)
            {
                return _output.AsMemory(0, length);
            }

            if (status == System.Buffers.OperationStatus.InvalidData)
            {
                throw new InvalidOperationException("Brotli compression failed.");
            }

            Array.Resize(ref _output, _output.Length * 2);
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            _encoder.Dispose();
            _budget.Release(MemoryUse.Compression, MemoryBytes);
        }
    }
}
