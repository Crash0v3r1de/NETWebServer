namespace NETWebServer.Bench.Report;

/// <summary>Repeated measurements of one value. Low and High are the 95% confidence interval of the mean.</summary>
public sealed record Summary(int Count, double Mean, double Deviation, double Low, double High, double Min, double Max)
{
    /// <summary>With one value nothing is known about the spread, so the interval has no limits.</summary>
    public static Summary? Of(IReadOnlyCollection<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count == 0)
        {
            return null;
        }

        double mean = values.Average();
        if (values.Count == 1)
        {
            return new Summary(1, mean, double.NaN, double.NegativeInfinity, double.PositiveInfinity, mean, mean);
        }

        double deviation = Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1));
        double margin = StudentT.Quantile95(values.Count - 1) * deviation / Math.Sqrt(values.Count);
        return new Summary(values.Count, mean, deviation, mean - margin, mean + margin, values.Min(), values.Max());
    }
}

public enum Verdict
{
    /// <summary>One side has no usable measurements.</summary>
    NoData,
    NoClearDifference,
    Better,
    Worse,
}

/// <summary>
/// One subject against another. The relative values are shares of the other subject's mean, so 0.1
/// means 10% higher.
/// </summary>
public sealed record Comparison(Verdict Verdict, double Relative, double Low, double High)
{
    /// <summary>A difference counts only above this share, and only if the interval excludes zero.</summary>
    public const double Threshold = 0.05;

    public static readonly Comparison None = new(Verdict.NoData, double.NaN, double.NaN, double.NaN);

    /// <summary>Welch's t interval for the difference of two means, which allows for unequal spread.</summary>
    public static Comparison Of(Summary? subject, Summary? other, bool higherIsBetter)
    {
        if (subject is null || other is null)
        {
            return None;
        }

        double difference = subject.Mean - other.Mean;
        if (other.Mean == 0)
        {
            // There is no share of zero. Equal is equal; anything else is left to the reader.
            return difference == 0 ? new(Verdict.NoClearDifference, 0, 0, 0) : None;
        }

        double scale = Math.Abs(other.Mean);
        if (subject.Count < 2 || other.Count < 2)
        {
            return new(Verdict.NoClearDifference, difference / scale, double.NegativeInfinity, double.PositiveInfinity);
        }

        double a = subject.Deviation * subject.Deviation / subject.Count;
        double b = other.Deviation * other.Deviation / other.Count;
        double margin = 0;
        if (a + b > 0)
        {
            double freedom = (a + b) * (a + b) / (a * a / (subject.Count - 1) + b * b / (other.Count - 1));
            margin = StudentT.Quantile95(freedom) * Math.Sqrt(a + b);
        }

        double relative = difference / scale;
        double low = (difference - margin) / scale;
        double high = (difference + margin) / scale;
        bool clear = Math.Abs(relative) > Threshold && (low > 0 || high < 0);
        Verdict verdict = !clear ? Verdict.NoClearDifference
            : relative > 0 == higherIsBetter ? Verdict.Better
            : Verdict.Worse;
        return new(verdict, relative, low, high);
    }
}

public static class StudentT
{
    // 97.5% points for 1 to 30 degrees of freedom, then for 40, 60, 120 and infinity.
    private static readonly double[] Table =
    [
        12.706, 4.303, 3.182, 2.776, 2.571, 2.447, 2.365, 2.306, 2.262, 2.228,
        2.201, 2.179, 2.160, 2.145, 2.131, 2.120, 2.110, 2.101, 2.093, 2.086,
        2.080, 2.074, 2.069, 2.064, 2.060, 2.056, 2.052, 2.048, 2.045, 2.042,
    ];

    private static readonly (double Freedom, double Value)[] Tail = [(30, 2.042), (40, 2.021), (60, 2.000), (120, 1.980), (double.PositiveInfinity, 1.960)];

    /// <summary>The t value for a two-sided 95% interval.</summary>
    public static double Quantile95(double freedom)
    {
        if (!(freedom >= 1))
        {
            return Table[0];
        }

        if (freedom < 30)
        {
            int whole = (int)freedom;
            return Between(freedom, (whole, Table[whole - 1]), (whole + 1, Table[whole]));
        }

        int i = 1;
        while (freedom > Tail[i].Freedom)
        {
            i++;
        }

        return Between(freedom, Tail[i - 1], Tail[i]);
    }

    // The value is close to a straight line in 1/freedom.
    private static double Between(double freedom, (double Freedom, double Value) a, (double Freedom, double Value) b)
    {
        double share = (1 / a.Freedom - 1 / freedom) / (1 / a.Freedom - 1 / b.Freedom);
        return a.Value + share * (b.Value - a.Value);
    }
}
