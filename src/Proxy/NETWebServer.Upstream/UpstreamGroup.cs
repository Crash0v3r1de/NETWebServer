using System.Net;
using NETWebServer.Core;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Net.Tls;

namespace NETWebServer.Upstream;

/// <summary>Numbers about one server address, for monitoring.</summary>
public readonly record struct PeerStatistics(string Server, int Active, int Idle, long Requests, long Failures, bool IsAvailable);

/// <summary>
/// Chooses a server for each request with nginx's smooth weighted round robin, and keeps idle
/// connections for later requests.
/// </summary>
public sealed class UpstreamGroup : IDisposable
{
    /// <summary>How long old addresses are used after their time while new ones are looked up.</summary>
    private const long MaxStaleMs = 60_000;

    private readonly Lock _lock = new();
    private readonly UpstreamSettings _settings;
    private readonly bool _hasNames;
    private readonly LinkedList<Waiter> _queue = [];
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

    public IReadOnlyList<PeerStatistics> Statistics
    {
        get
        {
            long now = Environment.TickCount64;
            lock (_lock)
            {
                return [.. _peers.Select(p => new PeerStatistics(
                    System.Text.Encoding.UTF8.GetString(p.Name.Span), p.Active, p.Idle.Count, p.Requests, p.Failures, !p.Server.IsDown && !IsFailing(p, now)))];
            }
        }
    }

    /// <summary>
    /// Chooses a server and counts a request for it. Every result must go to <see cref="Release"/>.
    /// Null means that no server can take the request.
    /// </summary>
    /// <param name="tried">Servers that this request has already used. The caller adds the result.</param>
    public ValueTask<Peer?> SelectAsync(IReadOnlyList<Peer> tried)
    {
        ArgumentNullException.ThrowIfNull(tried);
        LastUsed = Environment.TickCount64;
        return _hasNames && RefreshIfDue() is { } wait ? WaitThenSelectAsync(wait, tried) : SelectNow(tried);
    }

    /// <summary>Whether there may be a server for another try.</summary>
    public bool HasOther(IReadOnlyList<Peer> tried)
    {
        long now = Environment.TickCount64;
        lock (_lock)
        {
            return Array.Exists(_peers, p => !p.Server.IsDown && !Contains(tried, p) && !IsFailing(p, now));
        }
    }

    /// <summary>Tells how a request to a server ended. The connection must already be kept or closed.</summary>
    /// <param name="peer">From <see cref="SelectAsync"/>.</param>
    /// <param name="failed">Whether the server is to blame for a failure.</param>
    public void Release(Peer peer, bool failed)
    {
        ArgumentNullException.ThrowIfNull(peer);
        bool turnedOff = false;
        Waiter? served = null;
        Peer? next = null;
        lock (_lock)
        {
            peer.Active--;
            UpstreamServer server = peer.Server;
            if (failed)
            {
                long now = Environment.TickCount64;
                peer.Failures++;
                peer.Fails++;
                peer.FailedAt = now;
                peer.CheckedAt = now;
                if (server.MaxFails > 0)
                {
                    peer.EffectiveWeight = Math.Max(peer.EffectiveWeight - Math.Max(server.Weight / server.MaxFails, 1), 0);
                    turnedOff = peer.Fails == server.MaxFails && _peers.Length > 1;
                }
            }
            else if (peer.FailedAt < peer.CheckedAt)
            {
                // It was tried again after its last failure, and works.
                peer.Fails = 0;
            }

            for (LinkedListNode<Waiter>? node = _queue.First; node is not null; node = node.Next)
            {
                if (Pick(node.Value.Tried, out _) is { } free)
                {
                    _queue.Remove(node);
                    served = node.Value;
                    next = free;
                    break;
                }
            }
        }

        served?.Finish(Services.Timers, next);
        if (turnedOff)
        {
            Services.Log.Write(LogLevel.Warning, LogEvent.UpstreamUnavailable,
                $"server {Text(peer)} in \"{Name}\" has failed {peer.Server.MaxFails} times and is not used for {peer.Server.FailTimeout.TotalSeconds:0.###} s");
        }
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

        idle.ForEach(c => c.Dispose());
        waiting.ForEach(w => w.Finish(Services.Timers, null));
    }

    // --- Idle connections ---

    internal UpstreamConnection? TryTake(Peer peer, TlsClient? tls, string tlsName, Func<Transport, Translator>? wrap)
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

    private async ValueTask<Peer?> WaitThenSelectAsync(Task wait, IReadOnlyList<Peer> tried)
    {
        await wait.ConfigureAwait(false);
        return await SelectNow(tried).ConfigureAwait(false);
    }

    private ValueTask<Peer?> SelectNow(IReadOnlyList<Peer> tried)
    {
        Waiter waiter;
        lock (_lock)
        {
            // Those who already wait come first.
            bool busy = _queue.Count > 0;
            if (!busy && Pick(tried, out busy) is { } peer)
            {
                return new ValueTask<Peer?>(peer);
            }

            if (!busy || _disposed || _queue.Count >= _settings.QueueLength)
            {
                return new ValueTask<Peer?>((Peer?)null);
            }

            waiter = new Waiter(this, tried);
            _queue.AddLast(waiter);
        }

        Services.Timers.Schedule(waiter.Timer, (long)_settings.QueueTimeout.TotalMilliseconds);
        return new ValueTask<Peer?>(waiter.Task);
    }

    private Peer? Pick(IReadOnlyList<Peer> tried, out bool busy)
    {
        busy = false;
        return Pick(tried, backup: false, ref busy) ?? Pick(tried, backup: true, ref busy);
    }

    private Peer? Pick(IReadOnlyList<Peer> tried, bool backup, ref bool busy)
    {
        long now = Environment.TickCount64;
        Peer? best = null;
        int total = 0;
        foreach (Peer peer in _peers)
        {
            UpstreamServer server = peer.Server;
            if (server.IsBackup != backup || server.IsDown || Contains(tried, peer) || IsFailing(peer, now))
            {
                continue;
            }

            if (server.MaxConnections > 0 && peer.Active >= server.MaxConnections)
            {
                busy = true;
                continue;
            }

            peer.CurrentWeight += peer.EffectiveWeight;
            total += peer.EffectiveWeight;
            if (peer.EffectiveWeight < server.Weight)
            {
                peer.EffectiveWeight++;
            }

            if (best is null || peer.CurrentWeight > best.CurrentWeight)
            {
                best = peer;
            }
        }

        if (best is not null)
        {
            best.CurrentWeight -= total;
            best.Active++;
            best.Requests++;
            if (now - best.CheckedAt > best.Server.FailTimeout.TotalMilliseconds)
            {
                best.CheckedAt = now;
            }
        }

        return best;
    }

    /// <summary>A server that is alone is always tried, because there is nothing better.</summary>
    private bool IsFailing(Peer peer, long now) =>
        _peers.Length > 1 && peer.Server.MaxFails > 0 && peer.Fails >= peer.Server.MaxFails
        && now - peer.CheckedAt <= peer.Server.FailTimeout.TotalMilliseconds;

    private static bool Contains(IReadOnlyList<Peer> tried, Peer peer)
    {
        for (int i = 0; i < tried.Count; i++)
        {
            if (ReferenceEquals(tried[i], peer))
            {
                return true;
            }
        }

        return false;
    }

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
    }

    private static string Text(Peer peer) => System.Text.Encoding.UTF8.GetString(peer.Name.Span);

    /// <summary>A request that waits until a server has room for it.</summary>
    private sealed class Waiter : TaskCompletionSource<Peer?>, ITimeoutHandler
    {
        private readonly UpstreamGroup _group;

        public Waiter(UpstreamGroup group, IReadOnlyList<Peer> tried)
            : base(TaskCreationOptions.RunContinuationsAsynchronously)
        {
            _group = group;
            Tried = tried;
            Timer = new TimerNode(this);
        }

        public IReadOnlyList<Peer> Tried { get; }

        public TimerNode Timer { get; }

        public void Finish(TimerWheel timers, Peer? peer)
        {
            timers.Remove(Timer);
            SetResult(peer);
        }

        public void OnTimeout() => _group.GiveUp(this);
    }
}
