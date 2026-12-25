using System.Diagnostics;

namespace NETWebServer.Core.Tests;

public sealed class PreciseTimeTests
{
    [Fact]
    public void Moves_in_steps_of_a_millisecond()
    {
        // Other programs may take the processor away for a while, so one short step is enough.
        long smallest = long.MaxValue;
        long start = Stopwatch.GetTimestamp();
        long last = PreciseTime.Milliseconds;
        while (smallest > 1 && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5))
        {
            long now = PreciseTime.Milliseconds;
            Assert.True(now >= last);
            smallest = now > last ? Math.Min(smallest, now - last) : smallest;
            last = now;
        }

        Assert.Equal(1, smallest);
    }
}
