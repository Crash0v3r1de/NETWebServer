using System.Buffers;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Logging;

namespace NETWebServer.Http.Gateway;

/// <summary>The <c>mirror*</c> directives of one block.</summary>
internal sealed class MirrorSettings : IConfigSettings
{
    private bool _isOff;

    public List<string> Paths { get; private set; } = [];

    public bool? WithBody { get; set; }

    public long? MaxBodyBytes { get; set; }

    public int? MaxRequests { get; set; }

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (MirrorSettings?)outer;
        if (Paths.Count == 0 && !_isOff && from is not null)
        {
            Paths = from.Paths;
        }

        WithBody ??= from?.WithBody ?? true;
        MaxBodyBytes ??= from?.MaxBodyBytes ?? 64 * 1024;
        MaxRequests ??= from?.MaxRequests ?? 100;
    }

    public static void AddPath(DirectiveContext context)
    {
        var settings = context.Scope.Get<MirrorSettings>();
        string path = context.Arg(0);
        if (path == "off")
        {
            settings._isOff = true;
        }
        else if (path.StartsWith('/'))
        {
            settings.Paths.Add(path);
        }
        else
        {
            context.Error(0, "\"mirror\" needs the path of a location, or \"off\"");
        }

        if (settings._isOff && settings.Paths.Count > 0)
        {
            context.Error("\"mirror off\" cannot be combined with other \"mirror\" lines in one block");
        }
    }
}

/// <summary>
/// Sends copies of requests to other locations. The copies are requests of their own: the client
/// never waits for them, and when there are too many of them, they are left out.
/// </summary>
internal sealed class MirrorHandler(MirrorSettings settings) : IPhaseHandler
{
    private readonly byte[][] _paths = [.. settings.Paths.Select(Encoding.UTF8.GetBytes)];
    private readonly bool _withBody = settings.WithBody!.Value;
    private readonly int _maxBody = (int)settings.MaxBodyBytes!.Value;
    private readonly int _maxRequests = settings.MaxRequests!.Value;
    private int _running;

    public ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        if (exchange.Steps.HasFlag(RequestSteps.Mirror))
        {
            return new ValueTask<PhaseResult>(PhaseResult.Next);
        }

        exchange.Steps |= RequestSteps.Mirror;
        if (!_withBody || !exchange.HasRequestBody)
        {
            Start(exchange, null);
        }
        else if (exchange.RequestContentLength > _maxBody)
        {
            Skip(exchange, "its body is larger than \"mirror_max_body_size\"");
        }
        else if (exchange.BodyTap is null)
        {
            var body = new Body(this, exchange.Services.Budget);
            exchange.BodyTap = body;
            exchange.AddCleanup(body);
        }

        return new ValueTask<PhaseResult>(PhaseResult.Next);
    }

    private static void Skip(HttpExchange exchange, string reason) =>
        exchange.Services.Log.Write(LogLevel.Warning, LogEvent.MirrorSkipped, $"a request of client {exchange.Client} was not mirrored: {reason}");

    /// <summary>Starts one copy for each path. It takes over the body.</summary>
    private void Start(HttpExchange exchange, Body? body)
    {
        var copies = new List<SubRequest>(_paths.Length);
        foreach (byte[] path in _paths)
        {
            if (Interlocked.Increment(ref _running) > _maxRequests)
            {
                Interlocked.Decrement(ref _running);
                Skip(exchange, "\"mirror_max_requests\" copies are being sent already");
                break;
            }

            // The query is copied, because the client's request ends earlier.
            copies.Add(new SubRequest(exchange, SubRequestKind.Copy, path, exchange.Query.ToArray(), body?.Data ?? default));
        }

        ErrorLog log = exchange.Services.Log;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(copies.Select(RunAsync)).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                log.Write(LogLevel.Critical, LogEvent.RequestFailed, "a mirrored request failed because of an error in the server", e);
            }
            finally
            {
                body?.Free();
            }
        });
    }

    private async Task RunAsync(SubRequest copy)
    {
        try
        {
            using (copy)
            {
                // Errors are in the error log already, written by the handler that had them.
                _ = await copy.RunAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    /// <summary>Collects a request body while the real handler reads it. The copy starts when all of it is there.</summary>
    private sealed class Body(MirrorHandler owner, MemoryBudget budget) : IBodyTap, IRequestCleanup
    {
        private byte[] _bytes = [];
        private int _length;
        private bool _isOver;

        public ReadOnlyMemory<byte> Data => _bytes.AsMemory(0, _length);

        public void OnBody(HttpExchange exchange, ReadOnlySpan<byte> data)
        {
            if (_isOver)
            {
                return;
            }

            if (!TryAdd(data))
            {
                _isOver = true;
                Free();
                Skip(exchange, "its body is larger than \"mirror_max_body_size\", or the memory budget is used up");
                return;
            }

            if (data.IsEmpty || _length == exchange.RequestContentLength)
            {
                _isOver = true;
                owner.Start(exchange, this);
            }
        }

        /// <summary>A request whose body was never read to the end is not repeated elsewhere.</summary>
        public void RequestEnded(HttpExchange exchange)
        {
            if (!_isOver)
            {
                _isOver = true;
                Free();
            }
        }

        public void Free()
        {
            byte[] bytes = _bytes;
            _bytes = [];
            _length = 0;
            if (bytes.Length > 0)
            {
                budget.Release(MemoryUse.Buffers, bytes.Length);
                ArrayPool<byte>.Shared.Return(bytes);
            }
        }

        private bool TryAdd(ReadOnlySpan<byte> data)
        {
            if (_length + data.Length > owner._maxBody)
            {
                return false;
            }

            if (_length + data.Length > _bytes.Length)
            {
                byte[] larger = ArrayPool<byte>.Shared.Rent(Math.Max(_length + data.Length, Math.Min(_bytes.Length * 2, owner._maxBody)));
                if (!budget.TryCharge(MemoryUse.Buffers, larger.Length))
                {
                    ArrayPool<byte>.Shared.Return(larger);
                    return false;
                }

                int length = _length;
                Data.Span.CopyTo(larger);
                Free();
                (_bytes, _length) = (larger, length);
            }

            data.CopyTo(_bytes.AsSpan(_length));
            _length += data.Length;
            return true;
        }
    }
}
