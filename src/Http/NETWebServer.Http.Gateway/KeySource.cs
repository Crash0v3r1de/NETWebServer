using System.Text;
using NETWebServer.Logging;
using NETWebServer.Protocols.Jwt;

namespace NETWebServer.Http.Gateway;

/// <summary>
/// The keys that <c>auth_jwt_key_request</c> gets from a location. They are fetched when they are
/// first needed, by one request at a time, and again when they are old or a token names a new one.
/// </summary>
internal sealed class KeySource(string path, long cacheMs)
{
    private const int MaxBytes = 256 * 1024;

    /// <summary>At least this long between two attempts, whatever clients send.</summary>
    private const long MinPauseMs = 10_000;

    /// <summary>How long old keys are used if new ones cannot be fetched.</summary>
    private const long MaxExtraMs = 60 * 60 * 1000;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    private readonly byte[] _path = Encoding.UTF8.GetBytes(path);
    private readonly Lock _lock = new();
    private JwtKeySet? _keys;
    private long _fetchedAt;
    private long _triedAt = -MinPauseMs;
    private Task? _fetch;

    /// <summary>The current keys, or null if there are none.</summary>
    /// <param name="exchange">The request that needs them. Nothing about it is sent.</param>
    /// <param name="old">Keys that were not enough, to get newer ones, or null.</param>
    public async ValueTask<JwtKeySet?> GetAsync(HttpExchange exchange, JwtKeySet? old)
    {
        Task? fetch;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            JwtKeySet? keys = _keys is not null && now - _fetchedAt < cacheMs + MaxExtraMs ? _keys : null;
            bool isEnough = keys is not null && keys != old;
            if (isEnough && now - _fetchedAt < cacheMs)
            {
                return keys;
            }

            if (_fetch is null && now - _triedAt >= MinPauseMs)
            {
                _triedAt = now;
                var request = new SubRequest(exchange, SubRequestKind.Own, _path, default, maxResponse: MaxBytes);
                ErrorLog log = exchange.Services.Log;
                _fetch = Task.Run(() => FetchAsync(request, log));
            }

            fetch = _fetch;
            if (isEnough || fetch is null)
            {
                // Nobody waits for a fetch that only replaces usable keys.
                return keys == old ? null : keys;
            }
        }

        try
        {
            await fetch.WaitAsync(Patience).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }

        lock (_lock)
        {
            return _keys == old ? null : _keys;
        }
    }

    private async Task FetchAsync(SubRequest request, ErrorLog log)
    {
        string? problem = null;
        try
        {
            using (request)
            {
                if (!await request.RunAsync().ConfigureAwait(false) || request.Status != 200)
                {
                    problem = $"the answer has status {request.Status}, or is longer than {MaxBytes / 1024} KB";
                }
                else if (JwtKeySet.Parse(request.ResponseBody.ToArray(), out problem) is { } keys)
                {
                    lock (_lock)
                    {
                        _keys = keys;
                        _fetchedAt = Environment.TickCount64;
                    }
                }
            }
        }
        catch (Exception e)
        {
            problem = e.Message;
        }
        finally
        {
            lock (_lock)
            {
                _fetch = null;
            }
        }

        if (problem is not null)
        {
            log.Write(LogLevel.Error, LogEvent.AuthorityUnavailable, $"cannot get the keys for tokens from \"{path}\": {problem}");
        }
    }
}
