using System.Runtime.CompilerServices;
using System.Text;
using NETWebServer.Core;
using NETWebServer.Platform;

namespace NETWebServer.Http.StaticFiles;

/// <summary>Answers with a file, a directory's index, or a listing.</summary>
internal sealed class StaticHandler : IPhaseHandler, IContentTypes
{
    // Large enough to be cheap, small enough that a quick client does not hold a thread for long.
    private const int MaxDirectBytes = 1024 * 1024;

    private static readonly byte[] DefaultIndex = "index.html"u8.ToArray();

    private readonly StaticSettings _settings;
    private readonly FileCache? _cache;
    private readonly byte[] _location;
    private readonly bool _aliasIsFile;

    private readonly ValueTemplate[] _index;
    private readonly ReadOnlyMemory<byte> _defaultType;

    public StaticHandler(StaticSettings settings, HttpCoreSettings core)
    {
        _settings = settings;
        _cache = settings.Cache;
        _location = Encoding.UTF8.GetBytes(core.LocationPath);
        _defaultType = core.DefaultType!;
        _index = [.. settings.Index ?? []];

        // With an exact or regular expression location, the alias names the file itself.
        _aliasIsFile = settings.Alias is not null && (core.LocationModifier == "=" || core.LocationRegex is not null);
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public async ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        if (exchange.Method is not (Protocols.Http1.HttpMethod.Get or Protocols.Http1.HttpMethod.Head))
        {
            ErrorPages.Set(exchange, 405);
            exchange.AddHeader("Allow"u8, "GET, HEAD"u8);
            return PhaseResult.Done;
        }

        bool wantsDirectory = exchange.Path[^1] == '/' && !_aliasIsFile;
        using ServedFile file = Open(exchange, exchange.Path);
        if (wantsDirectory)
        {
            return ServeDirectory(exchange, file);
        }

        if (file.IsDirectory)
        {
            RedirectToDirectory(exchange);
            return PhaseResult.Done;
        }

        if (!file.IsFile)
        {
            Fail(exchange, file.Error);
            return PhaseResult.Done;
        }

        exchange.ContentType = TypeOf(exchange);
        if (_settings.BrotliStatic == true || _settings.GzipStatic == true)
        {
            exchange.AddHeader("Vary"u8, "Accept-Encoding"u8);
            if (OpenCompressed(exchange) is { } compressed)
            {
                using (compressed)
                {
                    await SendAsync(exchange, compressed).ConfigureAwait(false);
                    return PhaseResult.Done;
                }
            }
        }

        await SendAsync(exchange, file).ConfigureAwait(false);
        return PhaseResult.Done;
    }

    public ReadOnlyMemory<byte> TypeOf(HttpExchange exchange)
    {
        ReadOnlyMemory<byte> type = _settings.Types.Find(exchange.Path);
        return type.IsEmpty ? _defaultType : type;
    }

    /// <summary>The root directory for this request, for <c>$document_root</c>.</summary>
    public string? RootOf(HttpExchange exchange) =>
        _settings.Alias is not null ? _settings.Alias.Evaluate(exchange) : _settings.Root is null ? _settings.DefaultRoot : _settings.Root.Evaluate(exchange);

    /// <summary>The file for the current path, for <c>$request_filename</c>. It may not exist.</summary>
    public string? FileNameOf(HttpExchange exchange) =>
        Resolve(exchange, exchange.Path, out string? root, out ReadOnlySpan<byte> rest) ? _settings.Locator.NameOf(root!, rest) : null;

    /// <summary>Opens the file for a path. The result says why if there is none.</summary>
    public ServedFile Open(HttpExchange exchange, ReadOnlySpan<byte> path)
    {
        if (!Resolve(exchange, path, out string? root, out ReadOnlySpan<byte> rest))
        {
            return new ServedFile(OpenError.NotFound);
        }

        return _cache is null ? _settings.Locator.Open(root!, rest) : _cache.Open(_settings.Locator, root!, rest);
    }

    private bool Resolve(HttpExchange exchange, ReadOnlySpan<byte> path, out string? root, out ReadOnlySpan<byte> rest)
    {
        rest = path;
        root = RootOf(exchange);
        if (root is null)
        {
            return false;
        }

        if (_aliasIsFile)
        {
            // The directory of the file takes the place of the root.
            string file = root;
            root = Path.GetDirectoryName(file);
            rest = Encoding.UTF8.GetBytes("/" + Path.GetFileName(file));
            return root is not null;
        }

        if (_settings.Alias is not null)
        {
            // A path that was rewritten inside this location may not start with it any more.
            if (path.Length < _location.Length)
            {
                return false;
            }

            rest = path[_location.Length..];
        }

        return true;
    }

    private static void Fail(HttpExchange exchange, OpenError error)
    {
        if (error == OpenError.Failed)
        {
            exchange.Services.Log.Write(Logging.LogLevel.Error, Logging.LogEvent.RequestFailed, "a file could not be opened; the limit for open files may be reached");
        }

        ErrorPages.Set(exchange, error switch
        {
            OpenError.AccessDenied => 403,
            OpenError.Failed => 500,
            _ => 404,
        });
    }

    private static void RedirectToDirectory(HttpExchange exchange)
    {
        // Relative, so it needs no host name that the client could have chosen.
        byte[] buffer = new byte[exchange.Path.Length * 3 + exchange.Query.Length + 2];
        var address = new ByteWriter(buffer);
        UriText.Escape(ref address, exchange.Path, UriEscaping.Path);
        address.Append((byte)'/');
        if (!exchange.Query.IsEmpty)
        {
            address.Append((byte)'?');
            address.Append(exchange.Query);
        }

        ErrorPages.Set(exchange, 301);
        exchange.AddHeader("Location"u8, address.Written);
    }

    private PhaseResult ServeDirectory(HttpExchange exchange, ServedFile directory)
    {
        if (!directory.IsDirectory)
        {
            Fail(exchange, directory.Error);
            return PhaseResult.Done;
        }

        for (int i = 0; i < Math.Max(_index.Length, 1); i++)
        {
            ReadOnlySpan<byte> name = _index.Length == 0 ? DefaultIndex : _index[i].Evaluate(exchange).Span;
            if (name.IsEmpty)
            {
                continue;
            }

            if (name[0] == '/')
            {
                // As in nginx, an absolute path is used without looking for the file.
                return exchange.Redirect(name, exchange.KeepQuery());
            }

            byte[] rented = System.Buffers.ArrayPool<byte>.Shared.Rent(exchange.Path.Length + name.Length);
            try
            {
                exchange.Path.CopyTo(rented);
                name.CopyTo(rented.AsSpan(exchange.Path.Length));
                ReadOnlySpan<byte> path = rented.AsSpan(0, exchange.Path.Length + name.Length);
                using ServedFile file = Open(exchange, path);
                if (file.IsFile)
                {
                    // Not sent directly: another location may be responsible for this kind of file.
                    return exchange.Redirect(path, exchange.KeepQuery());
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
        }

        if (_settings.AutoIndex == true)
        {
            if (directory.RealPath is { } real)
            {
                DirectoryListing.Set(exchange, real, _settings);
            }
            else
            {
                Fail(exchange, OpenError.NotFound);
            }
        }
        else
        {
            ErrorPages.Set(exchange, 403);
        }

        return PhaseResult.Done;
    }

    private ServedFile? OpenCompressed(HttpExchange exchange)
    {
        AcceptedEncodings accepted = AcceptedEncodings.Of(exchange);
        return (_settings.BrotliStatic == true && accepted.Brotli ? Try(".br"u8, "br"u8) : null)
            ?? (_settings.GzipStatic == true && accepted.Gzip ? Try(".gz"u8, "gzip"u8) : null);

        ServedFile? Try(ReadOnlySpan<byte> ending, ReadOnlySpan<byte> encoding)
        {
            ServedFile file = Open(exchange, (byte[])[.. exchange.Path, .. ending]);
            if (!file.IsFile)
            {
                file.Dispose();
                return null;
            }

            exchange.AddHeader("Content-Encoding"u8, encoding);
            return file;
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    private static async ValueTask SendAsync(HttpExchange exchange, ServedFile file)
    {
        exchange.Status = 200;
        exchange.LastModified = file.Facts.ModifiedSeconds;
        exchange.ETag = file.ETag;
        exchange.ContentLength = file.Facts.Length;
        exchange.AcceptsRanges = true;

        // Conditions and ranges decide what is left to send.
        exchange.PrepareHead();
        if (!exchange.ResponseHasBody || exchange.IsBuiltInPage)
        {
            return;
        }

        long position = exchange.RangeStart;
        long remaining = exchange.ContentLength ?? file.Facts.Length;
        if (remaining == 0)
        {
            return;
        }

        // The system can send a file without copying it. A small one is still faster together with the head.
        bool direct = exchange.CanSendFiles && remaining > BufferPool.SmallBytes;
        BufferLease lease = default;
        try
        {
            while (remaining > 0)
            {
                if (direct)
                {
                    int sent = await exchange.SendFileAsync(file.Handle!, position, (int)Math.Min(remaining, MaxDirectBytes)).ConfigureAwait(false);
                    position += sent;
                    remaining -= sent;
                    if (sent == MaxDirectBytes || remaining == 0)
                    {
                        continue;
                    }

                    // The client is slower than the file. Sending the next piece in the usual way also waits for it.
                }

                if (lease.IsEmpty && !exchange.Services.Buffers.TryRent(
                    direct || remaining <= BufferPool.SmallBytes ? BufferSize.Small : BufferSize.Large, out lease))
                {
                    throw new HttpFailure(503, "the memory budget is used up");
                }

                Memory<byte> part = lease.Memory[..(int)Math.Min(lease.Length, remaining)];

                // Linux has no asynchronous reads from the page cache. .NET would only move the same
                // blocking call to another thread. On Windows they cost more than the reading itself, so
                // only large files use them.
                int count = OperatingSystem.IsWindows() && file.Facts.Length > MaxDirectBytes
                    ? await RandomAccess.ReadAsync(file.Handle!, part, position).ConfigureAwait(false)
                    : ContentFile.Read(file.Handle!, part.Span, position);
                if (count == 0)
                {
                    throw new HttpFailure(500, "a file became shorter while it was sent");
                }

                await exchange.WriteAsync(part[..count]).ConfigureAwait(false);
                position += count;
                remaining -= count;
            }
        }
        catch (IOException e)
        {
            throw new HttpFailure(500, $"a file could not be read: {e.Message}");
        }
        finally
        {
            if (!lease.IsEmpty)
            {
                lease.Return();
            }
        }
    }
}

/// <summary>Looks for the first file that exists.</summary>
internal sealed class TryFilesHandler(TryFiles rule, StaticHandler files) : IPhaseHandler
{
    public ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        foreach (ValueTemplate candidate in rule.Candidates)
        {
            ReadOnlySpan<byte> path = candidate.Evaluate(exchange).Span;
            if (path.IsEmpty || path[0] != '/')
            {
                byte[] complete = [(byte)'/', .. path];
                path = complete;
            }

            // Values from the client may contain dot segments, so the same rules apply as for a request.
            byte[] normal = new byte[path.Length];
            if (!PathNormalizer.TryNormalizeDecoded(path, normal, out int length))
            {
                continue;
            }

            using ServedFile file = files.Open(exchange, normal.AsSpan(0, length));
            if (path[^1] == '/' ? file.IsDirectory : file.IsFile)
            {
                if (!exchange.Path.SequenceEqual(normal.AsSpan(0, length)))
                {
                    exchange.Rewrite(normal.AsSpan(0, length), exchange.KeepQuery());
                }

                return new ValueTask<PhaseResult>(PhaseResult.Next);
            }
        }

        return new ValueTask<PhaseResult>(NotFound(exchange));
    }

    private PhaseResult NotFound(HttpExchange exchange)
    {
        if (rule.Named is not null)
        {
            return exchange.RedirectTo(rule.Named);
        }

        if (rule.Last is null)
        {
            ErrorPages.Set(exchange, rule.Status);
            return PhaseResult.Done;
        }

        return exchange.Redirect(rule.Last.Evaluate(exchange).Span, rule.Query?.Evaluate(exchange, UriEscaping.Query) ?? default);
    }
}
