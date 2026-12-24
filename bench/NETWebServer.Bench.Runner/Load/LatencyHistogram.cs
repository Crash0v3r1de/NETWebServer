using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace NETWebServer.Bench.Runner.Load;

/// <summary>
/// Counts times with less than 1% error and fixed memory. Each doubling of the time has 128 buckets.
/// Any thread may record.
/// </summary>
internal sealed class LatencyHistogram
{
    private const int SubBits = 7;
    private const int SubCount = 1 << SubBits;

    private readonly long[] _buckets = new long[SubCount * (64 - SubBits)];
    private long _count;
    private long _max;

    public long Count => Interlocked.Read(ref _count);

    public double MaxMs => Interlocked.Read(ref _max) / 1e6;

    /// <param name="ticks">A time in <see cref="Stopwatch"/> ticks.</param>
    public void Record(long ticks)
    {
        long nanoseconds = Math.Max(0, (long)(ticks * (1e9 / Stopwatch.Frequency)));
        Interlocked.Increment(ref _buckets[Index(nanoseconds)]);
        Interlocked.Increment(ref _count);
        long max = Interlocked.Read(ref _max);
        while (nanoseconds > max)
        {
            long seen = Interlocked.CompareExchange(ref _max, nanoseconds, max);
            if (seen == max)
            {
                break;
            }

            max = seen;
        }
    }

    /// <summary>The time in milliseconds that this share of the requests did not exceed.</summary>
    public double PercentileMs(double percentile)
    {
        long wanted = Math.Max(1, (long)Math.Ceiling(Count * percentile / 100));
        long seen = 0;
        for (int i = 0; i < _buckets.Length; i++)
        {
            seen += Interlocked.Read(ref _buckets[i]);
            if (seen >= wanted)
            {
                return Math.Min(Middle(i) / 1e6, MaxMs);
            }
        }

        return 0;
    }

    /// <summary>The whole distribution: one line per bucket that has requests.</summary>
    public string ToCsv()
    {
        var csv = new StringBuilder("latency_ms,requests,share_up_to\n");
        long seen = 0;
        for (int i = 0; i < _buckets.Length; i++)
        {
            long count = Interlocked.Read(ref _buckets[i]);
            if (count > 0)
            {
                seen += count;
                csv.Append(CultureInfo.InvariantCulture, $"{Middle(i) / 1e6:0.######},{count},{(double)seen / Count:0.########}\n");
            }
        }

        return csv.ToString();
    }

    internal static int Index(long value)
    {
        if (value < SubCount)
        {
            return (int)value;
        }

        int shift = BitOperations.Log2((ulong)value) - SubBits;
        return ((shift + 1) << SubBits) + (int)((value >> shift) - SubCount);
    }

    internal static double Middle(int index)
    {
        if (index < SubCount)
        {
            return index;
        }

        int shift = (index >> SubBits) - 1;
        return ((long)(SubCount + (index & (SubCount - 1))) << shift) + (1L << shift) / 2.0;
    }
}
