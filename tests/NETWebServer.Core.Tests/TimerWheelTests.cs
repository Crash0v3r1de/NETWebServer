namespace NETWebServer.Core.Tests;

public sealed class TimerWheelTests : IDisposable
{
    private readonly TimerWheel _wheel = new(tickMs: 10, startThread: false);
    private readonly long _now = Environment.TickCount64;

    public void Dispose() => _wheel.Dispose();

    [Fact]
    public void Fires_once_after_the_deadline_and_never_before()
    {
        var target = new Target();
        var node = new TimerNode(target);
        _wheel.ScheduleAt(node, _now + 100);
        _wheel.Advance(_now + 95);
        Assert.Equal(0, target.Fired);
        _wheel.Advance(_now + 120);
        Assert.Equal(1, target.Fired);
        _wheel.Advance(_now + 5000);
        Assert.Equal(1, target.Fired);
    }

    [Fact]
    public void Can_move_later_and_earlier()
    {
        var target = new Target();
        var node = new TimerNode(target);
        _wheel.ScheduleAt(node, _now + 100);
        _wheel.ScheduleAt(node, _now + 300);
        _wheel.Advance(_now + 250);
        Assert.Equal(0, target.Fired);
        _wheel.ScheduleAt(node, _now + 260);
        _wheel.Advance(_now + 280);
        Assert.Equal(1, target.Fired);
    }

    [Fact]
    public void Deadlines_beyond_one_turn_still_fire()
    {
        var target = new Target();
        var node = new TimerNode(target);
        _wheel.ScheduleAt(node, _now + 60_000);
        for (long t = 0; t < 59_990; t += 10)
        {
            _wheel.Advance(_now + t);
        }

        Assert.Equal(0, target.Fired);
        _wheel.Advance(_now + 60_020);
        Assert.Equal(1, target.Fired);
    }

    [Fact]
    public void A_long_pause_does_not_lose_timers()
    {
        var targets = Enumerable.Range(0, 500).Select(_ => new Target()).ToList();
        for (int i = 0; i < targets.Count; i++)
        {
            _wheel.ScheduleAt(new TimerNode(targets[i]), _now + i * 10);
        }

        _wheel.Advance(_now + 1_000_000);
        Assert.All(targets, t => Assert.Equal(1, t.Fired));
    }

    [Fact]
    public void Cancelled_and_removed_nodes_stay_silent_and_can_be_reused()
    {
        var target = new Target();
        var node = new TimerNode(target);
        _wheel.ScheduleAt(node, _now + 50);
        TimerWheel.Cancel(node);
        _wheel.Advance(_now + 100);
        Assert.Equal(0, target.Fired);
        _wheel.ScheduleAt(node, _now + 200);
        _wheel.Remove(node);
        _wheel.Advance(_now + 300);
        Assert.Equal(0, target.Fired);
        _wheel.ScheduleAt(node, _now + 400);
        _wheel.Advance(_now + 420);
        Assert.Equal(1, target.Fired);
    }

    [Fact]
    public void A_node_moved_while_other_handlers_run_does_not_fire()
    {
        var target = new Target();
        var node = new TimerNode(target);
        var other = new Target();
        var otherNode = new TimerNode(other);
        other.Action = () => _wheel.ScheduleAt(node, _now + 3_600_000);
        target.Action = () => _wheel.ScheduleAt(otherNode, _now + 3_600_000);
        _wheel.ScheduleAt(node, _now + 10);
        _wheel.ScheduleAt(otherNode, _now + 10);
        _wheel.Advance(_now + 50);
        Assert.Equal(1, target.Fired + other.Fired);
    }

    [Fact]
    public void Cancel_tells_whether_the_timeout_was_prevented()
    {
        var node = new TimerNode(new Target());
        Assert.False(TimerWheel.Cancel(node));
        _wheel.ScheduleAt(node, _now + 10);
        Assert.True(TimerWheel.Cancel(node));
        _wheel.ScheduleAt(node, _now + 10);
        _wheel.Advance(_now + 50);
        Assert.False(TimerWheel.Cancel(node));
    }

    [Fact]
    public void One_failing_handler_does_not_stop_the_others()
    {
        var errors = new List<Exception>();
        using var wheel = new TimerWheel(10, errors.Add, startThread: false);
        var targets = Enumerable.Range(0, 20).Select(i => new Target { Throw = i % 2 == 0 }).ToList();
        targets.ForEach(t => wheel.ScheduleAt(new TimerNode(t), _now + 10));
        wheel.Advance(_now + 50);
        Assert.All(targets, t => Assert.Equal(1, t.Fired));
        Assert.Equal(10, errors.Count);
    }

    /// <summary>Reschedules from many threads while the wheel turns; every node must fire in the end.</summary>
    [Fact]
    public async Task Concurrent_rescheduling_never_loses_a_timeout()
    {
        using var wheel = new TimerWheel(tickMs: 1);
        var targets = Enumerable.Range(0, 2000).Select(_ => new Target()).ToArray();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            var random = new Random(worker);
            for (int i = worker; i < targets.Length; i += 8)
            {
                var node = new TimerNode(targets[i]);
                for (int n = 0; n < 200; n++)
                {
                    wheel.Schedule(node, random.Next(0, 40));
                    if (random.Next(4) == 0)
                    {
                        TimerWheel.Cancel(node);
                    }
                }

                int before = Volatile.Read(ref targets[i].Fired);
                targets[i].Expected = before + 1;
                wheel.Schedule(node, 60);
            }
        })));
        await Task.Delay(1000);
        Assert.All(targets, t => Assert.True(t.Fired >= t.Expected, $"fired {t.Fired}, expected {t.Expected}"));
    }

    private sealed class Target : ITimeoutHandler
    {
        public int Fired;
        public int Expected;
        public bool Throw;
        public Action? Action;

        public void OnTimeout()
        {
            Interlocked.Increment(ref Fired);
            Action?.Invoke();
            if (Throw)
            {
                throw new InvalidOperationException("test");
            }
        }
    }
}
