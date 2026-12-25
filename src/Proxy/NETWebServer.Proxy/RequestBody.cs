using Microsoft.Win32.SafeHandles;
using NETWebServer.Core;
using NETWebServer.Http;

namespace NETWebServer.Proxy;

internal enum BodyKind
{
    /// <summary>There is none, or it must not be sent.</summary>
    None,

    /// <summary>All of it is in <see cref="RequestBody.Buffered"/>.</summary>
    Memory,

    /// <summary>All of it is in a temporary file.</summary>
    File,

    /// <summary>The start is in <see cref="RequestBody.Buffered"/>, and the client is still sending the rest.</summary>
    Stream,
}

/// <summary>The body of a client's request on its way to another server.</summary>
internal sealed class RequestBody : IDisposable
{
    private BufferLease _buffer;
    private int _length;
    private SafeFileHandle? _file;
    private bool _isRead;

    public BodyKind Kind { get; private set; }

    /// <summary>The number of bytes, or -1 if only the client knows.</summary>
    public long Length { get; private set; }

    public ReadOnlyMemory<byte> Buffered => _buffer.IsEmpty ? default : _buffer.Memory[.._length];

    public SafeFileHandle File => _file!;

    /// <summary>Whether part of the body was sent and is gone, so that the request cannot be sent again.</summary>
    public bool IsConsumed { get; set; }

    /// <summary>
    /// Reads a small body completely, so that the other server does not have to wait for a slow
    /// client, and the request can be sent again after a failure. A larger one goes to a file if
    /// that is wanted, and otherwise only its start is read.
    /// </summary>
    /// <param name="exchange">The request.</param>
    /// <param name="folder">Where to put the file, or null to pass the body on as it comes.</param>
    /// <param name="wait">False to take only what is here already, for calls that go on in both directions.</param>
    public async ValueTask PrepareAsync(HttpExchange exchange, string? folder, bool wait = true)
    {
        if (_isRead)
        {
            // After an internal redirect.
            return;
        }

        _isRead = true;
        Kind = BodyKind.None;
        if (!exchange.HasRequestBody)
        {
            return;
        }

        _buffer = Rent(exchange);
        bool ended = false;
        while (_length < _buffer.Length && !ended && (wait || exchange.IsBodyReady))
        {
            int count = await exchange.ReadBodyAsync(_buffer.Memory[_length..]).ConfigureAwait(false);
            _length += count;
            ended = count == 0;
        }

        Length = exchange.RequestContentLength;
        if (ended || Length == _length)
        {
            Kind = BodyKind.Memory;
            Length = _length;
        }
        else if (folder is null)
        {
            Kind = BodyKind.Stream;
        }
        else
        {
            await SaveAsync(exchange, folder).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        _buffer.Return();
        _buffer = default;
        _file?.Dispose();
        _file = null;
        _length = 0;
        _isRead = false;
        Length = 0;
        IsConsumed = false;
        Kind = BodyKind.None;
    }

    public static BufferLease Rent(HttpExchange exchange) =>
        exchange.Services.Buffers.TryRent(BufferSize.Medium, out BufferLease lease) ? lease : throw new HttpFailure(503, "the memory budget is used up");

    private async ValueTask SaveAsync(HttpExchange exchange, string folder)
    {
        BufferLease next = Rent(exchange);
        try
        {
            // The name is random, other accounts cannot enter the folder, and the file is deleted when it is closed.
            string path = Path.Combine(folder, Path.GetRandomFileName());
            _file = System.IO.File.OpenHandle(
                path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                FileOptions.Asynchronous | FileOptions.DeleteOnClose);
            if (!OperatingSystem.IsWindows())
            {
                // The open file stays usable, and nothing is left behind even after a crash.
                System.IO.File.Delete(path);
            }

            await RandomAccess.WriteAsync(_file, Buffered, 0).ConfigureAwait(false);
            long position = _length;
            int count;
            while ((count = await exchange.ReadBodyAsync(next.Memory).ConfigureAwait(false)) > 0)
            {
                await RandomAccess.WriteAsync(_file, next.Memory[..count], position).ConfigureAwait(false);
                position += count;
            }

            Kind = BodyKind.File;
            Length = position;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            exchange.Services.Log.Write(Logging.LogLevel.Error, Logging.LogEvent.RequestFailed, "a request body could not be saved to a temporary file", e);
            throw new HttpFailure(500, "the request body could not be saved");
        }
        finally
        {
            next.Return();
            _buffer.Return();
            _buffer = default;
            _length = 0;
        }
    }
}
