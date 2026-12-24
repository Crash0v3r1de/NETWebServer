namespace NETWebServer.Core;

/// <summary>Receives a timeout. Called on the timer thread, so it must be quick and must not block.</summary>
public interface ITimeoutHandler
{
    void OnTimeout();
}

/// <summary>One reusable timeout. Create it once per connection and reschedule it as needed.</summary>
public sealed class TimerNode(ITimeoutHandler handler)
{
    internal const long NotScheduled = long.MaxValue;

    internal readonly ITimeoutHandler Handler = handler;
    internal long Deadline = NotScheduled;
    internal long VisitTick = NotScheduled;
    internal TimerNode? Previous;
    internal TimerNode? Next;
    internal int Slot;
}

/// <summary>
/// Coarse timeouts for very many connections. Moving a deadline later costs only one write:
/// the wheel notices the new deadline when it next visits the node. Timeouts fire up to about
/// two ticks late, never early.
/// </summary>
public sealed class TimerWheel : IDisposable
{
    private const int Slots = 256;

    private readonly Shard[] _shards;
    private readonly int _tickMs;
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly Thread? _thread;
    private readonly List<Action> _periodic = [];
    private readonly Action<Exception>? _onError;

    public TimerWheel(int tickMs = 250, Action<Exception>? onError = null, bool startThread = true)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(tickMs, 1);
        _tickMs = tickMs;
        _onError = onError;
        _shards = new Shard[Math.Clamp(Environment.ProcessorCount, 1, 16)];
        long tick = Environment.TickCount64 / tickMs;
        for (int i = 0; i < _shards.Length; i++)
        {
            _shards[i] = new Shard { CurrentTick = tick };
        }

        if (startThread)
        {
            _thread = new Thread(Run) { IsBackground = true, Name = "nws-timer" };
            _thread.Start();
        }
    }

    /// <summary>Sets when the node times out, replacing any earlier deadline.</summary>
    public void Schedule(TimerNode node, long timeoutMs) => ScheduleAt(node, Environment.TickCount64 + timeoutMs);

    /// <summary>
    /// Stops the node from timing out. It can be scheduled again. Returns false if it was not
    /// scheduled, or if the timeout has already begun and its handler has run or is about to.
    /// </summary>
    public static bool Cancel(TimerNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        return Interlocked.Exchange(ref node.Deadline, TimerNode.NotScheduled) != TimerNode.NotScheduled;
    }

    /// <summary>Cancels the node and drops the wheel's reference to it. Call it when the owner closes.</summary>
    public void Remove(TimerNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        Cancel(node);
        Shard shard = ShardOf(node);
        lock (shard)
        {
            if (node.VisitTick != TimerNode.NotScheduled)
            {
                shard.Unlink(node);
            }
        }
    }

    /// <summary>Runs an action about once per second on the timer thread. Register before traffic starts.</summary>
    public void EverySecond(Action action)
    {
        lock (_periodic)
        {
            _periodic.Add(action);
        }
    }

    public void Dispose()
    {
        _stop.Set();
        if (_thread is not null && _thread != Thread.CurrentThread)
        {
            _thread.Join();
        }

        _stop.Dispose();
    }

    internal void ScheduleAt(TimerNode node, long deadlineMs)
    {
        ArgumentNullException.ThrowIfNull(node);
        long due = deadlineMs / _tickMs + 1;

        // Full fence between writing the deadline and reading the visit tick. Advance() does the
        // reverse, so one of the two always sees the other's write and no timeout is lost.
        Interlocked.Exchange(ref node.Deadline, deadlineMs);
        if (Volatile.Read(ref node.VisitTick) <= due)
        {
            return;
        }

        Shard shard = ShardOf(node);
        lock (shard)
        {
            if (node.VisitTick != TimerNode.NotScheduled)
            {
                if (node.VisitTick <= due)
                {
                    return;
                }

                shard.Unlink(node);
            }

            shard.Link(node, due);
        }
    }

    internal void Advance(long nowMs)
    {
        long target = nowMs / _tickMs;
        var expired = new List<(TimerNode Node, long Deadline)>();
        foreach (Shard shard in _shards)
        {
            lock (shard)
            {
                // After a long pause one full turn visits every slot; more would be wasted work.
                long from = Math.Max(shard.CurrentTick + 1, target - Slots + 1);
                shard.CurrentTick = Math.Max(shard.CurrentTick, target);
                for (long tick = from; tick <= target; tick++)
                {
                    TimerNode? node = shard.Heads[tick % Slots];
                    while (node is not null)
                    {
                        TimerNode? next = node.Next;
                        shard.Unlink(node);
                        long deadline = Interlocked.CompareExchange(ref node.Deadline, 0, 0);
                        if (deadline == TimerNode.NotScheduled)
                        {
                            // Cancelled: leave it out until it is scheduled again.
                        }
                        else if (deadline <= nowMs)
                        {
                            expired.Add((node, deadline));
                        }
                        else
                        {
                            shard.Link(node, Math.Max(deadline / _tickMs + 1, target + 1));
                        }

                        node = next;
                    }
                }
            }
        }

        foreach ((TimerNode node, long deadline) in expired)
        {
            // Handlers take time, so the node may have been cancelled or moved since it was collected.
            if (Interlocked.CompareExchange(ref node.Deadline, TimerNode.NotScheduled, deadline) == deadline)
            {
                Guard(node.Handler.OnTimeout);
            }
        }
    }

    private Shard ShardOf(TimerNode node) =>
        _shards[(uint)System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(node) % (uint)_shards.Length];

    private void Run()
    {
        long nextPeriodic = Environment.TickCount64 + 1000;
        while (!_stop.Wait(_tickMs))
        {
            long now = Environment.TickCount64;
            Advance(now);
            if (now >= nextPeriodic)
            {
                nextPeriodic = now + 1000;
                Action[] actions;
                lock (_periodic)
                {
                    actions = [.. _periodic];
                }

                foreach (Action action in actions)
                {
                    Guard(action);
                }
            }
        }
    }

    /// <summary>One failing handler must not stop every other timeout in the server.</summary>
    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            _onError?.Invoke(e);
        }
    }

    private sealed class Shard
    {
        public readonly TimerNode?[] Heads = new TimerNode?[Slots];
        public long CurrentTick;

        public void Link(TimerNode node, long due)
        {
            // Far deadlines wait in the last slot and are moved on when that slot is visited.
            long tick = Math.Clamp(due, CurrentTick + 1, CurrentTick + Slots - 1);
            int slot = (int)(tick % Slots);
            node.Slot = slot;
            node.Previous = null;
            node.Next = Heads[slot];
            if (node.Next is not null)
            {
                node.Next.Previous = node;
            }

            Heads[slot] = node;
            Volatile.Write(ref node.VisitTick, tick);
        }

        public void Unlink(TimerNode node)
        {
            if (node.Previous is null)
            {
                Heads[node.Slot] = node.Next;
            }
            else
            {
                node.Previous.Next = node.Next;
            }

            if (node.Next is not null)
            {
                node.Next.Previous = node.Previous;
            }

            node.Previous = null;
            node.Next = null;
            Interlocked.Exchange(ref node.VisitTick, TimerNode.NotScheduled);
        }
    }
}
