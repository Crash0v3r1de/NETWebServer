using System.Runtime.CompilerServices;
using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Store;

namespace NETWebServer.Http.Access;

/// <summary>Applies <c>limit_req</c> lines of one location.</summary>
/// <param name="settings">The settings of the location.</param>
/// <param name="limits">The lines to apply.</param>
/// <param name="late">Whether their keys are known only after the access phase.</param>
internal sealed class RateLimitHandler(LimitSettings settings, IEnumerable<RateLimit> limits, bool late) : IPhaseHandler
{
    private readonly RateLimit[] _limits = [.. limits];
    private readonly bool _dryRun = settings.RateDryRun!.Value;
    private readonly int _status = settings.RateStatus!.Value;
    private readonly LogLevel _level = settings.RateLevel!.Value;

    public ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        // Once for each request, also when it is redirected inside the server.
        if (late ? exchange.Steps.HasFlag(RequestSteps.LateRateLimit) : exchange.RateLimit != LimitStatus.None)
        {
            return new ValueTask<PhaseResult>(PhaseResult.Next);
        }

        long now = PreciseTime.Milliseconds;
        long delay = 0;
        exchange.Steps |= late ? RequestSteps.LateRateLimit : RequestSteps.None;
        exchange.RateLimit = exchange.RateLimit == LimitStatus.None ? LimitStatus.Passed : exchange.RateLimit;
        Span<UInt128> keys = stackalloc UInt128[Math.Min(_limits.Length, 16)];
        for (int i = 0; i < _limits.Length; i++)
        {
            RateLimit limit = _limits[i];
            if (!limit.Zone.TryGetKey(exchange, out UInt128 key))
            {
                continue;
            }

            // With several limits, none counts the request before all of them accept it.
            bool single = _limits.Length == 1;
            if (!limit.Zone.Zone.TryTake(key, now, limit.Zone.Rate, limit.Burst, commit: single, out long excess))
            {
                return new ValueTask<PhaseResult>(Reject(exchange, limit, excess));
            }

            if (i < keys.Length)
            {
                keys[i] = key;
            }

            if (excess > limit.DelayAfter)
            {
                delay = Math.Max(delay, (excess - limit.DelayAfter) * 1000 / limit.Zone.Rate);
            }
        }

        if (_limits.Length > 1)
        {
            for (int i = 0; i < _limits.Length; i++)
            {
                UInt128 key = i < keys.Length ? keys[i] : _limits[i].Zone.TryGetKey(exchange, out UInt128 again) ? again : default;
                if (key != default)
                {
                    _limits[i].Zone.Zone.TryTake(key, now, _limits[i].Zone.Rate, long.MaxValue, commit: true, out _);
                }
            }
        }

        if (delay == 0)
        {
            return new ValueTask<PhaseResult>(PhaseResult.Next);
        }

        exchange.RateLimit = _dryRun ? LimitStatus.DelayedDryRun : LimitStatus.Delayed;
        return _dryRun ? new ValueTask<PhaseResult>(PhaseResult.Next) : DelayAsync((int)Math.Min(delay, int.MaxValue));
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<PhaseResult> DelayAsync(int milliseconds)
    {
        await Task.Delay(milliseconds).ConfigureAwait(false);
        return PhaseResult.Next;
    }

    private PhaseResult Reject(HttpExchange exchange, RateLimit limit, long excess)
    {
        ErrorLog log = exchange.Services.Log;
        if (log.IsEnabled(_level))
        {
            log.Write(_level, LogEvent.RequestLimited,
                $"client {exchange.Client.ToIPAddress()} is over the request rate of zone \"{limit.Zone.Name}\" by {excess / LimitZone.OneRequest}{(_dryRun ? ", dry run" : "")}");
        }

        exchange.RateLimit = _dryRun ? LimitStatus.RejectedDryRun : LimitStatus.Rejected;
        if (_dryRun)
        {
            return PhaseResult.Next;
        }

        ErrorPages.Set(exchange, _status);
        return PhaseResult.Done;
    }
}

/// <summary>Applies <c>limit_conn</c> lines of one location, as <see cref="RateLimitHandler"/>.</summary>
internal sealed class ConnectionLimitHandler : IPhaseHandler
{
    private readonly ConnectionLimit[] _limits;
    private readonly bool _late;
    private readonly bool _dryRun;
    private readonly int _status;
    private readonly LogLevel _level;
    private readonly ObjectPool<Ticket> _tickets;

    public ConnectionLimitHandler(LimitSettings settings, IEnumerable<ConnectionLimit> limits, bool late)
    {
        _limits = [.. limits];
        _late = late;
        _dryRun = settings.ConnectionDryRun!.Value;
        _status = settings.ConnectionStatus!.Value;
        _level = settings.ConnectionLevel!.Value;
        _tickets = new ObjectPool<Ticket>(() => new Ticket(this), maxKept: 256);
    }

    public ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        if (_late ? exchange.Steps.HasFlag(RequestSteps.LateConnectionLimit) : exchange.ConnectionLimit != LimitStatus.None)
        {
            return new ValueTask<PhaseResult>(PhaseResult.Next);
        }

        exchange.Steps |= _late ? RequestSteps.LateConnectionLimit : RequestSteps.None;
        exchange.ConnectionLimit = exchange.ConnectionLimit == LimitStatus.None ? LimitStatus.Passed : exchange.ConnectionLimit;
        foreach (ConnectionLimit limit in _limits)
        {
            if (!limit.Zone.TryGetKey(exchange, out UInt128 key))
            {
                continue;
            }

            LimitZone zone = limit.Zone.Zone;
            if (!zone.TryEnter(key, limit.Max))
            {
                return new ValueTask<PhaseResult>(Reject(exchange, limit));
            }

            Ticket ticket = _tickets.Rent();
            ticket.Zone = zone;
            ticket.Key = key;
            exchange.AddCleanup(ticket);
        }

        return new ValueTask<PhaseResult>(PhaseResult.Next);
    }

    private PhaseResult Reject(HttpExchange exchange, ConnectionLimit limit)
    {
        ErrorLog log = exchange.Services.Log;
        if (log.IsEnabled(_level))
        {
            log.Write(_level, LogEvent.RequestLimited,
                $"client {exchange.Client.ToIPAddress()} is over the limit of open requests in zone \"{limit.Zone.Name}\", or the zone is full{(_dryRun ? ", dry run" : "")}");
        }

        exchange.ConnectionLimit = _dryRun ? LimitStatus.RejectedDryRun : LimitStatus.Rejected;
        if (_dryRun)
        {
            return PhaseResult.Next;
        }

        ErrorPages.Set(exchange, _status);
        return PhaseResult.Done;
    }

    /// <summary>One counted request.</summary>
    private sealed class Ticket(ConnectionLimitHandler owner) : IRequestCleanup
    {
        public LimitZone Zone { get; set; } = null!;

        public UInt128 Key { get; set; }

        public void RequestEnded(HttpExchange exchange)
        {
            Zone.Leave(Key);
            owner._tickets.Return(this);
        }
    }
}
