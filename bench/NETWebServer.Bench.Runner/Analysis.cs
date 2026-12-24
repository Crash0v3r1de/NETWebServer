namespace NETWebServer.Bench.Runner;

internal static class Analysis
{
    /// <summary>
    /// How many slots after an overload pass before latency is normal again, or null if it never is.
    /// Normal means at most twice the latency before the overload (and at least 1 ms of room) for
    /// five slots in a row.
    /// </summary>
    public static int? FindRecovery(IReadOnlyList<double> slots, int overloadStart, int overloadEnd)
    {
        const int InARow = 5;

        // The first slots include the start of the load.
        double[] before = [.. slots.Take(overloadStart).Skip(Math.Min(5, overloadStart / 2)).Order()];
        if (before.Length == 0)
        {
            return null;
        }

        double normal = before[before.Length / 2];
        double limit = Math.Max(2 * normal, normal + 1);
        for (int start = overloadEnd; start + InARow <= slots.Count; start++)
        {
            if (Enumerable.Range(start, InARow).All(i => slots[i] <= limit))
            {
                return start - overloadEnd;
            }
        }

        return null;
    }

    /// <summary>The slope of the best straight line through the points, per unit of X.</summary>
    public static double Slope(IReadOnlyList<(double X, double Y)> points)
    {
        if (points.Count < 2)
        {
            return 0;
        }

        double x = points.Average(p => p.X);
        double y = points.Average(p => p.Y);
        double spread = points.Sum(p => (p.X - x) * (p.X - x));
        return spread == 0 ? 0 : points.Sum(p => (p.X - x) * (p.Y - y)) / spread;
    }
}
