namespace NETWebServer.Upstream;

/// <summary>Counts events of the last few seconds in ten steps. Not safe for several threads.</summary>
internal sealed class RateWindow(TimeSpan length)
{
    private const int Steps = 10;

    private readonly long _stepMs = Math.Max((long)length.TotalMilliseconds / Steps, 1);
    private readonly int[] _all = new int[Steps];
    private readonly int[] _marked = new int[Steps];
    private long _step;

    public int All { get; private set; }

    /// <summary>Those that were counted as something special, for example as errors.</summary>
    public int Marked { get; private set; }

    public void Add(long now, int all, int marked)
    {
        Advance(now);
        int index = (int)(_step % Steps);
        _all[index] += all;
        _marked[index] += marked;
        All += all;
        Marked += marked;
    }

    /// <summary>Forgets what is too old.</summary>
    public void Advance(long now)
    {
        long step = now / _stepMs;
        for (long next = Math.Max(_step + 1, step - Steps + 1); next <= step; next++)
        {
            int index = (int)(next % Steps);
            All -= _all[index];
            Marked -= _marked[index];
            _all[index] = 0;
            _marked[index] = 0;
        }

        _step = step;
    }

    public void Clear()
    {
        Array.Clear(_all);
        Array.Clear(_marked);
        All = 0;
        Marked = 0;
    }
}
