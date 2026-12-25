using System.Net;
using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Net.Tls;
using NETWebServer.Upstream.Balancing;

namespace NETWebServer.Upstream;

/// <summary>Numbers about one server address, for monitoring.</summary>
/// <param name="Server">Its address.</param>
/// <param name="Active">Requests in progress.</param>
/// <param name="Idle">Connections that wait for a request.</param>
/// <param name="Requests">All requests so far.</param>
/// <param name="Failures">Those that it did not answer properly.</param>
/// <param name="IsAvailable">Whether it gets new requests.</param>
/// <param name="IsHealthy">What the last health checks have said.</param>
/// <param name="IsOpen">Whether the circuit breaker keeps requests away.</param>
public readonly record struct PeerStatistics(string Server, int Active, int Idle, long Requests, long Failures, bool IsAvailable, bool IsHealthy, bool IsOpen);

/// <summary>
/// Chooses a server for each request, remembers which servers work, and keeps idle connections for
/// later requests.
/// </summary>
public sealed class UpstreamGroup : IDisposable
{
    /// <summary>How long old addresses are used after their time while new ones are looked up.</summary>
    private const long MaxStaleMs = 60_000;

    private static readonly TimeSpan RetryWindow = TimeSpan.FromSeconds(10);

    private readonly Lock _lock = new();
    private readonly UpstreamSettings _settings;
    private readonly bool _hasNames;
    private readonly LinkedList<Waiter> _queue = [];
    private readonly Balancer _balancer;
    private readonly HealthMonitor? _health;

    // Requests, and among them those that were sent again.
    private readonly RateWindow _retries = new(RetryWindow);
    private long? _toldAboutRetries;
    private Peer[] _peers = [];
    private int _idle;
    private bool _disposed;

    // Looking up names.
    private Task? _refresh;
    private long _refreshAt = long.MinValue;
    private bool _wasResolved;

    public UpstreamGroup(UpstreamSettings settings, UpstreamServices services)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        Services = services;
        _hasNames = settings.Servers.Any(s => s.Address is null);
        _peers = [.. settings.Servers.Where(s => s.Address is not null).Select(s => new Peer(this, s, s.Address!))];
        _balancer = Balancer.Create(this);
        _balancer.SetPeers(_peers);
        if (settings.HealthCheck is { } check)
        {
            _health = new HealthMonitor(this, check);
            _health.SetPeers(_peers);
            if (_hasNames)
            {
                // The checks should have found out what works before the first request comes.
                _ = RefreshIfDue();
            }
        }
    }

    public string Name => _settings.Name;

    public int BusyStatus => _settings.BusyStatus;

    /// <summary>When it was last used, for dropping groups that were made for a single request.</summary>
    public long LastUsed { get; private set; } = Environment.TickCount64;

    internal UpstreamServices Services { get; }

    internal UpstreamSettings Settings => _settings;

    /// <summary>Whether a request is using one of the servers or waiting for one.</summary>
    public bool IsInUse
    {
        get
        {
            lock (_lock)
            {
                return _queue.Count > 0 || Array.Exists(_peers, p => p.Active > 0) || _refresh is not null;
            }
        }
    }

    internal IReadOnlyList<Peer> Peers => _peers;

    public IReadOnlyList<PeerStatistics> Statistics
    {
        get
        {
            long now = Environment.TickCount64;
            lock (_lock)
            {
                return [.. _peers.Select(p => new PeerStatistics(
                    System.Text.Encoding.UTF8.GetString(p.Name.Span), p.Active, p.Idle.Count, p.Requests, p.Failures,
                    !p.Server.IsDown && IsAvailable(p, now), p.IsHealthy, p.IsOpen))];
            }
        }
    }

    /// <summary>Requests that were sent again in all time.</summary>
    public long Retries { get; private set; }

    /// <summary>Requests that were not sent again because there were too many already.</summary>
    public long RefusedRetries { get; private set; }

    /// <summary>
    /// Chooses a server and counts a request for it. Every result must go to <see cref="Release"/>.
    /// Null means that no server can take the request.
    /// </summary>
    /// <param name="choice">The request, with the servers that it has already used.</param>
    public ValueTask<Peer?> SelectAsync(Choice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        LastUsed = Environment.TickCount64;
        return _hasNames && RefreshIfDue() is { } wait ? WaitThenSelectAsync(wait, choice) : SelectNow(choice);
    }

    /// <summary>Whether there may be a server for another try.</summary>
    public bool HasOther(Choice choice)
    {
        ArgumentNullException.ThrowIfNull(choice);
        long now = Environment.TickCount64;
        lock (_lock)
        {
            return Array.Exists(_peers, p => p.Server is { IsDown: false, IsDraining: false } && !choice.HasTried(p) && IsAvailable(p, now));
        }
    }

    /// <summary>
    /// Asks whether a request that a server may already have worked on can be sent to another one.
    /// The budget keeps a failure of one server from becoming too much work for the others.
    /// </summary>
    public bool TryRetry()
    {
        bool tell;
        long now = Environment.TickCount64;
        lock (_lock)
        {
            _retries.Advance(now);
            if (_settings.RetryBudget is not { } budget || _retries.Marked < budget.Minimum + ((long)_retries.All * budget.Percent / 100))
            {
                _retries.Add(now, 0, 1);
                Retries++;
                return true;
            }

            RefusedRetries++;
            tell = _toldAboutRetries is not { } last || now - last > RetryWindow.TotalMilliseconds;
            _toldAboutRetries = tell ? now : _toldAboutRetries;
        }

        if (tell)
        {
            Services.Log.Write(LogLevel.Warning, LogEvent.RetriesRefused,
                $"\"{Name}\" has sent as many requests again as \"retry_budget\" allows; failed requests are answered with an error until there are fewer");
        }

        return false;
    }

    /// <summary>Tells how a request to a server ended. The connection must already be kept or closed.</summary>
    /// <param name="choice">The request.</param>
    /// <param name="peer">From <see cref="SelectAsync"/>.</param>
    /// <param name="outcome">How it went.</param>
    public void Release(Choice choice, Peer peer, Outcome outcome)
    {
        ArgumentNullException.ThrowIfNull(choice);
        ArgumentNullException.ThrowIfNull(peer);
        string? news = null;
        LogLevel level = LogLevel.Warning;
        List<(Waiter, Peer)>? served;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            peer.Active--;
            UpstreamServer server = peer.Server;
            if (outcome.IsFailure)
            {
                peer.Failures++;
                peer.Fails++;
                peer.FailedAt = now;
                peer.CheckedAt = now;
                if (server.MaxFails > 0)
                {
                    peer.EffectiveWeight = Math.Max(peer.EffectiveWeight - Math.Max(server.Weight / server.MaxFails, 1), 0);
                    if (peer.Fails == server.MaxFails && _peers.Length > 1)
                    {
                        news = $"has failed {server.MaxFails} times and is not used for {server.FailTimeout.TotalSeconds:0.###} s";
                    }
                }
            }
            else if (peer.FailedAt < peer.CheckedAt)
            {
                // It was tried again after its last failure, and works.
                if (peer.Fails >= server.MaxFails && server.MaxFails > 0)
                {
                    StartSlowly(peer, now);
                }

                peer.Fails = 0;
            }

            if (outcome is { IsError: false, HeadMs: >= 0 })
            {
                bool untilHead = _settings.Method is BalancingMethod.LeastTimeToHead or BalancingMethod.RandomLeastTimeToHead;
                LeastTime.Measure(peer, untilHead ? outcome.HeadMs : outcome.TotalMs, now);
            }

            if (peer.Errors is not null)
            {
                news = Judge(peer, choice.IsTrial, outcome.IsError, now, ref level) ?? news;
            }

            choice.IsTrial = false;
            served = ServeQueue(now);
        }

        served?.ForEach(s => s.Item1.Finish(Services.Timers, s.Item2));
        if (news is not null)
        {
            Tell(level, peer, news);
        }
    }

    /// <summary>Tells the result of a health check.</summary>
    /// <param name="peer">The server.</param>
    /// <param name="problem">What is wrong, or null.</param>
    internal void Report(Peer peer, string? problem)
    {
        HealthCheckSettings check = _settings.HealthCheck!;
        List<(Waiter, Peer)>? served = null;
        lock (_lock)
        {
            bool isGood = problem is null;
            bool isFirst = !peer.IsChecked;
            peer.IsChecked = true;
            if (isGood == peer.IsHealthy)
            {
                peer.OppositeChecks = 0;
                if (!isFirst || isGood)
                {
                    return;
                }
            }
            else if (!TryChange(peer, isGood, check))
            {
                return;
            }
            else
            {
                served = ServeQueue(Environment.TickCount64);
            }
        }

        served?.ForEach(s => s.Item1.Finish(Services.Timers, s.Item2));
        Tell(problem is null ? LogLevel.Notice : LogLevel.Error, peer, problem is null ? "has passed its health check and is used" : $"is not used, because it failed its health check: {problem}");
    }

    private bool TryChange(Peer peer, bool isGood, HealthCheckSettings check)
    {
        if (++peer.OppositeChecks < (isGood ? check.Passes : check.Fails))
        {
            return false;
        }

        peer.OppositeChecks = 0;
        peer.IsHealthy = isGood;
        if (isGood)
        {
            // The checks have the last word, so older failures are forgotten.
            peer.Fails = 0;
            peer.EffectiveWeight = peer.Server.Weight;
            StartSlowly(peer, Environment.TickCount64);
        }

        return true;
    }

    private void Tell(LogLevel level, Peer peer, string news) => Services.Log.Write(
        level, level == LogLevel.Notice ? LogEvent.UpstreamRecovered : LogEvent.UpstreamUnavailable, $"server {Text(peer)} in \"{Name}\" {news}");

    // --- What is known about servers. The lock is held. ---

    /// <summary>Whether a balancing method may choose a server.</summary>
    /// <param name="peer">The server.</param>
    /// <param name="choice">The request.</param>
    /// <param name="now">The current time.</param>
    /// <param name="busy">Set if it could be chosen if it had fewer requests.</param>
    internal bool CanUse(Peer peer, Choice choice, long now, ref bool busy) =>
        !peer.Server.IsDraining && CanUseWhileDraining(peer, choice, now, ref busy);

    private bool CanUseWhileDraining(Peer peer, Choice choice, long now, ref bool busy)
    {
        if (peer.Server.IsDown || choice.HasTried(peer) || !IsAvailable(peer, now))
        {
            return false;
        }

        bool isFull = peer.Server.MaxConnections > 0 && peer.Active >= peer.Server.MaxConnections;
        busy |= isFull;
        return !isFull;
    }

    private bool IsAvailable(Peer peer, long now) =>
        peer.IsHealthy && !IsFailing(peer, now) && (!peer.IsOpen || (now >= peer.OpenUntil && !peer.HasTrial));

    private static void StartSlowly(Peer peer, long now) => peer.RampStart = peer.Server.SlowStart > TimeSpan.Zero ? now : 0;

    /// <summary>The circuit breaker. Returns what to write to the log if it has changed.</summary>
    private string? Judge(Peer peer, bool isTrial, bool? isError, long now, ref LogLevel level)
    {
        CircuitBreakerSettings breaker = _settings.Breaker!;
        RateWindow errors = peer.Errors!;
        if (peer.IsOpen)
        {
            // Requests from before it opened say nothing new.
            if (!isTrial)
            {
                return null;
            }

            peer.HasTrial = false;
            if (isError is null)
            {
                return null;
            }

            if (isError.Value && MayEject(peer, now))
            {
                return Open("still answers with errors");
            }

            peer.IsOpen = false;
            peer.ClosedAt = now;
            errors.Clear();
            StartSlowly(peer, now);
            level = LogLevel.Notice;
            return "is used again";
        }

        if (isError is null)
        {
            return null;
        }

        errors.Add(now, 1, isError.Value ? 1 : 0);
        if (!isError.Value || errors.All < breaker.MinRequests || (long)errors.Marked * 100 < (long)errors.All * breaker.ErrorPercent || !MayEject(peer, now))
        {
            return null;
        }

        if (now - peer.ClosedAt > breaker.OpenTime.TotalMilliseconds * 10)
        {
            peer.Openings = 0;
        }

        return Open($"has failed {errors.Marked} of {errors.All} requests");

        string Open(string reason)
        {
            // Two, four and at most eight times as long if it did not help.
            TimeSpan time = breaker.OpenTime * (1 << Math.Min(peer.Openings, 3));
            peer.Openings++;
            peer.IsOpen = true;
            peer.HasTrial = false;
            peer.OpenUntil = now + (long)time.TotalMilliseconds;
            errors.Clear();
            return $"{reason} and is not used for {time.TotalSeconds:0.###} s";
        }
    }

    /// <summary>Whether enough servers are left without this one. Overloading the others would help nobody.</summary>
    private bool MayEject(Peer peer, long now)
    {
        int all = 0;
        int missing = 1;
        foreach (Peer other in _peers)
        {
            if (other.Server.IsBackup == peer.Server.IsBackup && other.Server is { IsDown: false, IsDraining: false })
            {
                all++;
                missing += other != peer && (other.IsOpen || !IsAvailable(other, now)) ? 1 : 0;
            }
        }

        return missing * 100 <= all * _settings.Breaker!.MaxEjectedPercent;
    }

    /// <summary>Finds servers for the requests that wait. The caller tells them after it has left the lock.</summary>
    private List<(Waiter Waiter, Peer Peer)>? ServeQueue(long now)
    {
        List<(Waiter, Peer)>? served = null;
        for (LinkedListNode<Waiter>? node = _queue.First; node is not null;)
        {
            LinkedListNode<Waiter>? next = node.Next;
            if (Pick(node.Value.Choice, now, out _) is { } peer)
            {
                _queue.Remove(node);
                (served ??= []).Add((node.Value, peer));
            }
            else if (node.Value.Choice.Tried.Count == 0)
            {
                // It could have used any server, so the others need not ask.
                break;
            }

            node = next;
        }

        return served;
    }

    /// <summary>Closes the idle connections. Requests in progress go on.</summary>
    public void Dispose()
    {
        List<UpstreamConnection> idle;
        List<Waiter> waiting;
        lock (_lock)
        {
            _disposed = true;
            idle = [.. _peers.SelectMany(p => p.Idle)];
            foreach (Peer peer in _peers)
            {
                peer.Idle.Clear();
            }

            _idle = 0;
            waiting = [.. _queue];
            _queue.Clear();
        }

        _health?.Dispose();
        idle.ForEach(c => c.Dispose());
        waiting.ForEach(w => w.Finish(Services.Timers, null));
    }

    // --- Idle connections ---

    internal UpstreamConnection? TryTake(Peer peer, TlsClient? tls, string tlsName, Func<Transport, BufferPool, Translator>? wrap)
    {
        while (true)
        {
            UpstreamConnection? found;
            lock (_lock)
            {
                // The one used last is the one most likely to be open still.
                int index = peer.Idle.FindLastIndex(c => c.Fits(tls, tlsName, wrap));
                if (index < 0)
                {
                    return null;
                }

                found = peer.Idle[index];
                peer.Idle.RemoveAt(index);
                _idle--;
            }

            if (found.TryWake())
            {
                return found;
            }

            found.Dispose();
        }
    }

    /// <summary>Keeps a connection for later, or closes it if there are enough.</summary>
    internal void Keep(UpstreamConnection connection)
    {
        UpstreamConnection? extra = null;
        connection.Sleep();
        lock (_lock)
        {
            if (_disposed || connection.Peer.IsRemoved || _settings.MaxIdle == 0)
            {
                extra = connection;
            }
            else
            {
                if (_idle == _settings.MaxIdle)
                {
                    // Give up the one that has waited longest.
                    foreach (Peer peer in _peers)
                    {
                        if (peer.Idle.Count > 0 && (extra is null || peer.Idle[0].IdleSince < extra.IdleSince))
                        {
                            extra = peer.Idle[0];
                        }
                    }

                    extra!.Peer.Idle.Remove(extra);
                    _idle--;
                }

                connection.Peer.Idle.Add(connection);
                _idle++;
            }
        }

        extra?.Dispose();
    }

    /// <summary>Takes out an idle connection that must be closed. Returns false if a request has just taken it.</summary>
    internal bool TryRemoveIdle(UpstreamConnection connection)
    {
        lock (_lock)
        {
            if (!connection.Peer.Idle.Remove(connection))
            {
                return false;
            }

            _idle--;
            return true;
        }
    }

    // --- Choosing ---

    private async ValueTask<Peer?> WaitThenSelectAsync(Task wait, Choice choice)
    {
        await wait.ConfigureAwait(false);
        return await SelectNow(choice).ConfigureAwait(false);
    }

    private ValueTask<Peer?> SelectNow(Choice choice)
    {
        Waiter waiter;
        long now = Environment.TickCount64;
        lock (_lock)
        {
            if (choice.Tried.Count == 0)
            {
                _retries.Add(now, 1, 0);
            }

            // Those who already wait come first.
            bool busy = _queue.Count > 0;
            if (!busy && Pick(choice, now, out busy) is { } peer)
            {
                return new ValueTask<Peer?>(peer);
            }

            if (!busy || _disposed || _queue.Count >= _settings.QueueLength)
            {
                return new ValueTask<Peer?>((Peer?)null);
            }

            waiter = new Waiter(this, choice);
            _queue.AddLast(waiter);
        }

        Services.Timers.Schedule(waiter.Timer, (long)_settings.QueueTimeout.TotalMilliseconds);
        return new ValueTask<Peer?>(waiter.Task);
    }

    /// <summary>Chooses a server and counts the request. The lock is held.</summary>
    private Peer? Pick(Choice choice, long now, out bool busy)
    {
        busy = false;
        Peer? peer = FindOwn(choice, now) ?? _balancer.Pick(choice, now, ref busy);
        if (peer is null)
        {
            return null;
        }

        peer.Active++;
        peer.Requests++;
        choice.Add(peer);
        if (now - peer.CheckedAt > peer.Server.FailTimeout.TotalMilliseconds)
        {
            peer.CheckedAt = now;
        }

        choice.IsTrial = peer.IsOpen;
        peer.HasTrial |= peer.IsOpen;
        return peer;
    }

    /// <summary>The server that the client belongs to, if it can be used.</summary>
    private Peer? FindOwn(Choice choice, long now)
    {
        bool busy = false;
        foreach (Peer peer in _settings.IsSticky && !choice.Token.IsEmpty ? _peers : [])
        {
            if (choice.BelongsTo(peer))
            {
                return CanUseWhileDraining(peer, choice, now, ref busy) ? peer : null;
            }
        }

        return null;
    }

    /// <summary>A server that is alone is always tried, because there is nothing better.</summary>
    private bool IsFailing(Peer peer, long now) =>
        _peers.Length > 1 && peer.Server.MaxFails > 0 && peer.Fails >= peer.Server.MaxFails
        && now - peer.CheckedAt <= peer.Server.FailTimeout.TotalMilliseconds;

    private void GiveUp(Waiter waiter)
    {
        lock (_lock)
        {
            if (!_queue.Remove(waiter))
            {
                return;
            }
        }

        waiter.Finish(Services.Timers, null);
    }

    // --- Names ---

    /// <summary>Starts looking up names when it is time. Returns a task if the request must wait for it.</summary>
    private Task? RefreshIfDue()
    {
        long now = Environment.TickCount64;
        if (now < Volatile.Read(ref _refreshAt))
        {
            return null;
        }

        lock (_lock)
        {
            if (_disposed || now < _refreshAt)
            {
                return null;
            }

            _refresh ??= Task.Run(RefreshAsync);
            return _wasResolved && now - _refreshAt < MaxStaleMs ? null : _refresh;
        }
    }

    private async Task RefreshAsync()
    {
        var found = new List<(UpstreamServer Server, EndPoint Address)>();
        TimeSpan valid = TimeSpan.FromDays(1);
        foreach (UpstreamServer server in _settings.Servers)
        {
            if (server.Address is not null)
            {
                found.Add((server, server.Address));
                continue;
            }

            ResolvedName result;
            try
            {
                result = await server.Resolver!.ResolveAsync(server.Host).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                result = new ResolvedName([], TimeSpan.FromSeconds(5), e.Message);
            }

            valid = result.ValidFor < valid ? result.ValidFor : valid;
            if (result.Error is null)
            {
                // Sorted, because DNS servers change the order each time and round robin does that job here.
                found.AddRange(result.Addresses.Select(a => new IPEndPoint(a, server.Port)).DistinctBy(a => a.ToString()).OrderBy(a => a.ToString(), StringComparer.Ordinal).Select(a => (server, (EndPoint)a)));
                continue;
            }

            Services.Log.Write(LogLevel.Error, LogEvent.UpstreamNotResolved, $"cannot find the address of \"{server.Host}\" in \"{Name}\": {result.Error}");
            found.AddRange(_peers.Where(p => p.Server == server).Select(p => (server, p.Address)));
        }

        var closed = new List<UpstreamConnection>();
        lock (_lock)
        {
            // Servers that stay keep their connections and what is known about them.
            Peer[] old = _peers;
            _peers = [.. found.Select(f => Array.Find(old, p => p.Server == f.Server && p.Address.Equals(f.Address)) ?? new Peer(this, f.Server, f.Address))];
            _balancer.SetPeers(_peers);
            if (_wasResolved)
            {
                // A server that joins a busy group is new, unlike those of the first lookup.
                foreach (Peer peer in _peers.Except(old))
                {
                    StartSlowly(peer, Environment.TickCount64);
                }
            }

            foreach (Peer peer in old.Except(_peers))
            {
                peer.IsRemoved = true;
                closed.AddRange(peer.Idle);
                _idle -= peer.Idle.Count;
                peer.Idle.Clear();
            }

            _refreshAt = Environment.TickCount64 + (long)valid.TotalMilliseconds;
            _wasResolved = true;
            _refresh = null;
        }

        closed.ForEach(c => c.Dispose());
        _health?.SetPeers(_peers);
    }

    private static string Text(Peer peer) => System.Text.Encoding.UTF8.GetString(peer.Name.Span);

    /// <summary>A request that waits until a server has room for it.</summary>
    private sealed class Waiter : TaskCompletionSource<Peer?>, ITimeoutHandler
    {
        private readonly UpstreamGroup _group;

        public Waiter(UpstreamGroup group, Choice choice)
            : base(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            _group = group;
            Choice = choice;
            Timer = new TimerNode(this);
        }

        public Choice Choice { get; }

        public TimerNode Timer { get; }

        public void Finish(TimerWheel timers, Peer? peer)
        {
            timers.Remove(Timer);
            SetResult(peer);
        }

        public void OnTimeout() => _group.GiveUp(this);
    }
}
