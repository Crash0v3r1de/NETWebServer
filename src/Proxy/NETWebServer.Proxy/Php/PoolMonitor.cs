using System.Net.Sockets;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Php.Contracts;

namespace NETWebServer.Proxy;

/// <summary>
/// Asks managed pools how they are, for the metrics, and tells them once that there is a new
/// configuration. A pool can only answer; it can never make the web server do anything.
/// </summary>
internal sealed class PoolMonitor : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(3);

    private readonly State[] _pools;
    private readonly TimerWheel _timers;
    private readonly ErrorLog _log;
    private readonly CancellationTokenSource _stop = new();

    public PoolMonitor(IEnumerable<PhpPool> pools, TimerWheel timers, ErrorLog log)
    {
        _pools = [.. pools.Select(p => new State(p))];
        _timers = timers;
        _log = log;
        foreach (State pool in _pools)
        {
            _ = Task.Run(() => WatchAsync(pool));
        }
    }

    public void Dispose()
    {
        // Not disposed, because the tasks may still look at it.
        _stop.Cancel();
    }

    public void WriteMetrics(MetricsText text)
    {
        Write("php_pool_up", "gauge", "1 if the PHP pool answers.", s => s.Last is null ? 0 : 1);
        Write("php_workers", "gauge", "PHP workers that should run.", s => s.Last?.Workers ?? s.Pool.Workers);
        Write("php_workers_running", "gauge", "PHP workers that run.", s => s.Last?.Running ?? 0);
        Write("php_workers_started_total", "counter", "PHP workers started since the pool started.", s => s.Last?.Started ?? 0);
        Write("php_worker_crashes_total", "counter", "PHP workers that ended with an error.", s => s.Last?.Crashes ?? 0);
        Write("php_memory_bytes", "gauge", "Memory of all PHP workers of the pool.", s => s.Last?.Memory ?? 0);

        void Write(string name, string type, string help, Func<State, double> value)
        {
            text.Begin(name, type, help);
            foreach (State pool in _pools)
            {
                text.Add(value(pool), ("pool", pool.Pool.Name));
            }
        }
    }

    private async Task WatchAsync(State state)
    {
        byte request = PoolRequest.Reload;
        bool? wasUp = null;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                string? problem;
                try
                {
                    (state.Last, problem) = await AskAsync(state.Pool, request).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    // Watching must go on, whatever happens.
                    (state.Last, problem) = (null, e.Message);
                }

                bool isUp = state.Last is not null;
                if (isUp)
                {
                    request = PoolRequest.Status;
                }

                if (!isUp && wasUp != false)
                {
                    _log.Write(LogLevel.Error, LogEvent.PoolUnreachable, $"php_pool \"{state.Pool.Name}\" does not answer: {problem}");
                }
                else if (isUp && wasUp == false)
                {
                    _log.Write(LogLevel.Notice, LogEvent.PoolUnreachable, $"php_pool \"{state.Pool.Name}\" answers again");
                }

                wasUp = isUp;
                await Task.Delay(Interval, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The configuration is no longer used.
        }
    }

    private async Task<(PoolStatus? Status, string? Problem)> AskAsync(PhpPool pool, byte request)
    {
        (Transport? transport, string? problem) = await ConnectAsync(pool).ConfigureAwait(false);
        if (transport is null)
        {
            return (null, problem);
        }

        var timer = new Timer(_ => transport.Abort(), null, Patience, Timeout.InfiniteTimeSpan);
        try
        {
            if (!(await transport.SendAsync(new[] { request }).ConfigureAwait(false)).Ok)
            {
                return (null, "the connection broke");
            }

            byte[] answer = new byte[PoolStatus.MaxBytes + 1];
            int length = 0;
            while (length < answer.Length && !answer.AsSpan(0, length).Contains((byte)'\n'))
            {
                IoResult result = await transport.ReceiveAsync(answer.AsMemory(length)).ConfigureAwait(false);
                if (!result.Ok || result.Bytes == 0)
                {
                    return (null, "it gave no answer in time");
                }

                length += result.Bytes;
            }

            return PoolStatus.TryParse(answer.AsSpan(0, length), out PoolStatus status) ? (status, null) : (null, "its answer is not valid");
        }
        finally
        {
            await timer.DisposeAsync().ConfigureAwait(false);
            transport.Dispose();
        }
    }

    private async Task<(Transport? Transport, string? Problem)> ConnectAsync(PhpPool pool)
    {
        if (OperatingSystem.IsWindows())
        {
            (PipeTransport? pipe, Platform.PipeError error) = await PipeTransport.ConnectAsync(new PipeEndPoint(pool.StatusPipe, PhpPools.Owners(pool)), (long)Patience.TotalMilliseconds).ConfigureAwait(false);
            return (pipe, pipe is null ? $"cannot connect ({error}); does the service \"{pool.Service}\" run?" : null);
        }

        (Socket? socket, SocketError failure) = await Connector.ConnectAsync(new UnixDomainSocketEndPoint(pool.StatusSocket), _timers, (long)Patience.TotalMilliseconds).ConfigureAwait(false);
        return socket is null ? (null, $"cannot connect ({failure}); does the service \"{pool.Service}\" run?") : (new SocketTransport(socket), null);
    }

    private sealed class State(PhpPool pool)
    {
        private volatile object? _last;

        public PhpPool Pool { get; } = pool;

        public PoolStatus? Last
        {
            get => (PoolStatus?)_last;
            set => _last = value;
        }
    }
}
