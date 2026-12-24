using NETWebServer.Bench.Report;

namespace NETWebServer.Bench.Tests;

public class StatisticsTests
{
    [Theory]
    [InlineData(1, 12.706)]
    [InlineData(9, 2.262)]
    [InlineData(18, 2.101)]
    [InlineData(35, 2.030)]
    [InlineData(1e9, 1.960)]
    public void T_values_match_the_published_table(double freedom, double expected) =>
        Assert.Equal(expected, StudentT.Quantile95(freedom), 0.002);

    [Fact]
    public void T_values_fall_steadily_between_table_entries()
    {
        for (double f = 1; f < 200; f += 0.1)
        {
            Assert.True(StudentT.Quantile95(f + 0.1) <= StudentT.Quantile95(f));
        }
    }

    [Fact]
    public void Interval_of_a_known_sample()
    {
        // Mean 5, deviation 2.1381, t(7) 2.365: margin 1.788.
        Summary s = Summary.Of([2, 4, 4, 4, 5, 5, 7, 9])!;
        Assert.Equal(5, s.Mean);
        Assert.Equal(2.1381, s.Deviation, 0.0001);
        Assert.Equal(3.212, s.Low, 0.001);
        Assert.Equal(6.788, s.High, 0.001);
    }

    [Fact]
    public void One_value_never_proves_a_difference()
    {
        Assert.Null(Summary.Of([]));
        Comparison c = Comparison.Of(Summary.Of([200]), Summary.Of([100]), higherIsBetter: true);
        Assert.Equal(Verdict.NoClearDifference, c.Verdict);
        Assert.Equal(1, c.Relative);
    }

    [Theory]
    [InlineData(new double[] { 104, 104.1, 103.9 }, false, Verdict.NoClearDifference)] // certain, but under 5%
    [InlineData(new double[] { 80, 110, 140 }, false, Verdict.NoClearDifference)] // over 5%, but not certain
    [InlineData(new double[] { 119, 120, 121 }, false, Verdict.Worse)]
    [InlineData(new double[] { 119, 120, 121 }, true, Verdict.Better)]
    [InlineData(new double[] { 79, 80, 81 }, false, Verdict.Better)]
    [InlineData(new double[] { 79, 80, 81 }, true, Verdict.Worse)]
    public void A_difference_needs_both_size_and_certainty(double[] values, bool higherIsBetter, Verdict expected) =>
        Assert.Equal(expected, Comparison.Of(Summary.Of(values), Summary.Of([99.9, 100, 100.1]), higherIsBetter).Verdict);

    [Fact]
    public void Missing_and_zero_values_are_not_compared()
    {
        Assert.Equal(Verdict.NoData, Comparison.Of(null, Summary.Of([1, 2]), true).Verdict);
        Assert.Equal(Verdict.NoData, Comparison.Of(Summary.Of([1, 2]), Summary.Of([0, 0]), true).Verdict);
        Assert.Equal(Verdict.NoClearDifference, Comparison.Of(Summary.Of([0, 0]), Summary.Of([0, 0]), true).Verdict);
    }

    /// <summary>The interval must hold the true difference in about 95% of all experiments.</summary>
    [Fact]
    public void Intervals_cover_the_truth()
    {
        var random = new Random(1);
        int covered = 0;
        for (int i = 0; i < 4000; i++)
        {
            Comparison c = Comparison.Of(Sample(110, 4), Sample(100, 10), true);
            covered += c.Low <= 0.10 && c.High >= 0.10 ? 1 : 0;
        }

        // The other mean is itself uncertain, so the share is not exact.
        Assert.InRange(covered / 4000.0, 0.92, 0.98);

        Summary Sample(double mean, double deviation) => Summary.Of([.. Enumerable.Range(0, 10).Select(_ =>
            mean + deviation * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()))])!;
    }
}
