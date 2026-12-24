using System.Globalization;

namespace NETWebServer.Bench.Report;

internal static class Format
{
    public static string Value(double value, string unit) => unit switch
    {
        "bytes" => Bytes(value),
        "" => value.ToString("#,0.#", CultureInfo.InvariantCulture),
        _ => $"{Plain(value)} {unit}",
    };

    /// <summary>The mean, with half the width of its 95% interval.</summary>
    public static string Mean(Summary? summary, string unit) => summary is null ? "-"
        : summary.Count < 2 ? Value(summary.Mean, unit)
        : $"{Value(summary.Mean, unit)} ±{Relative(summary.High - summary.Mean, summary.Mean)}";

    /// <summary>For example "-12% (-15% to -9%)".</summary>
    public static string Difference(Comparison comparison)
    {
        if (comparison.Verdict == Verdict.NoData)
        {
            return "-";
        }

        return double.IsFinite(comparison.Low)
            ? $"{Percent(comparison.Relative)} ({Percent(comparison.Low)} to {Percent(comparison.High)})"
            : Percent(comparison.Relative);
    }

    public static string Certain(Comparison comparison) => comparison.Verdict switch
    {
        Verdict.Better => "Yes, better",
        Verdict.Worse => "Yes, worse",
        Verdict.NoClearDifference => double.IsFinite(comparison.Low) ? "No clear difference" : "Measured once, cannot tell",
        _ => "-",
    };

    public static string Compact(double value) => value switch
    {
        >= 1e9 => (value / 1e9).ToString("0.##", CultureInfo.InvariantCulture) + "G",
        >= 1e6 => (value / 1e6).ToString("0.##", CultureInfo.InvariantCulture) + "M",
        >= 1e4 => (value / 1e3).ToString("0.##", CultureInfo.InvariantCulture) + "K",
        _ => Plain(value),
    };

    private static string Bytes(double value)
    {
        double size = Math.Abs(value);
        return size >= 1 << 20 ? $"{Plain(value / (1 << 20))} MB" : size >= 1024 ? $"{Plain(value / 1024)} KB" : $"{Plain(value)} B";
    }

    private static string Plain(double value) => value.ToString(
        Math.Abs(value) switch { >= 100 => "#,0", >= 10 => "0.0", >= 1 => "0.00", _ => "0.###" }, CultureInfo.InvariantCulture);

    private static string Percent(double share) => (share * 100).ToString("+0.0;-0.0;0", CultureInfo.InvariantCulture) + "%";

    private static string Relative(double part, double whole) =>
        whole == 0 ? "0%" : (Math.Abs(part / whole) * 100).ToString("0.#", CultureInfo.InvariantCulture) + "%";
}
