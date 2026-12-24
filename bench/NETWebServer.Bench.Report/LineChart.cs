using System.Globalization;
using System.Text;

namespace NETWebServer.Bench.Report;

/// <param name="Name">Shown in the legend.</param>
/// <param name="Color">0 to 4. A subject keeps its colour in every chart.</param>
/// <param name="Points">In order of X.</param>
internal sealed record Series(string Name, int Color, IReadOnlyList<(double X, double Y)> Points);

/// <summary>A line chart as inline SVG, without scripts. Pointing at a dot shows its values.</summary>
internal sealed record LineChart(string Title, string XTitle, string YTitle, IReadOnlyList<Series> Series)
{
    private const int Width = 760;
    private const int Height = 300;
    private const int Left = 64;
    private const int Right = 16;
    private const int Top = 26;
    private const int Bottom = 44;

    /// <summary>Labels for X values 0, 1, 2 and so on, instead of a number axis.</summary>
    public IReadOnlyList<string>? Categories { get; init; }

    public string ToHtml()
    {
        (double X, double Y)[] all = [.. Series.SelectMany(s => s.Points)];
        if (all.Length == 0)
        {
            return "";
        }

        double xStep = Categories is null ? Step(all.Max(p => p.X)) : 1;
        double xMax = Categories is null ? Ceiling(all.Max(p => p.X), xStep) : Math.Max(1, Categories.Count - 1);
        double yStep = Step(all.Max(p => p.Y));
        double yMax = Ceiling(all.Max(p => p.Y), yStep);

        var html = new StringBuilder($"<figure><figcaption>{Document.Encode(Title)}</figcaption>\n<div class=\"legend\">");
        foreach (Series series in Series)
        {
            html.Append($"<span><span class=\"key k{series.Color}\"></span>{Document.Encode(series.Name)}</span>");
        }

        html.Append($"</div>\n<svg viewBox=\"0 0 {Width} {Height}\" role=\"img\" aria-label=\"{Document.Encode(Title)}\">\n");
        Text(html, 0, 12, "start", YTitle);
        Text(html, (Left + Width - Right) / 2.0, Height - 6, "middle", XTitle);
        for (double y = 0; y <= yMax + yStep / 2; y += yStep)
        {
            html.Append(CultureInfo.InvariantCulture, $"<line class=\"grid\" x1=\"{Left}\" x2=\"{Width - Right}\" y1=\"{Y(y):F1}\" y2=\"{Y(y):F1}\"/>");
            Text(html, Left - 8, Y(y) + 4, "end", Number(y));
        }

        for (double x = 0; x <= xMax + xStep / 2; x += xStep)
        {
            if (Categories is null || x < Categories.Count)
            {
                Text(html, X(x), Height - Bottom + 18, "middle", Categories is null ? Number(x) : Categories[(int)x]);
            }
        }

        foreach (Series series in Series)
        {
            html.Append($"\n<polyline class=\"line c{series.Color}\" points=\"")
                .AppendJoin(' ', series.Points.Select(p => string.Create(CultureInfo.InvariantCulture, $"{X(p.X):F1},{Y(p.Y):F1}"))).Append("\"/>");

            // Dots on a dense line would hide it.
            bool dots = series.Points.Count <= 20;
            foreach ((double px, double py) in series.Points)
            {
                string label = $"{series.Name}: {(Categories is null ? Number(px) : Categories[(int)px])}, {Number(py)}";
                html.Append(CultureInfo.InvariantCulture, $"<g><title>{Document.Encode(label)}</title><circle class=\"hit\" cx=\"{X(px):F1}\" cy=\"{Y(py):F1}\" r=\"10\"/>");
                if (dots)
                {
                    html.Append(CultureInfo.InvariantCulture, $"<circle class=\"dot f{series.Color}\" cx=\"{X(px):F1}\" cy=\"{Y(py):F1}\" r=\"5\"/>");
                }

                html.Append("</g>");
            }
        }

        return html.Append("\n</svg></figure>\n").ToString();

        double X(double value) => Left + value / xMax * (Width - Left - Right);
        double Y(double value) => Height - Bottom - value / yMax * (Height - Top - Bottom);
    }

    private static void Text(StringBuilder html, double x, double y, string anchor, string text) =>
        html.Append(CultureInfo.InvariantCulture, $"<text x=\"{x:F1}\" y=\"{y:F1}\" text-anchor=\"{anchor}\">{Document.Encode(text)}</text>");

    /// <summary>A round distance between grid lines that gives three to six of them.</summary>
    internal static double Step(double max)
    {
        if (!(max > 0))
        {
            return 1;
        }

        double power = Math.Pow(10, Math.Floor(Math.Log10(max)));
        double share = max / power;
        return power * (share <= 1.5 ? 0.25 : share <= 3 ? 0.5 : share <= 6 ? 1 : 2);
    }

    private static double Ceiling(double max, double step) => Math.Max(step, Math.Ceiling(max / step - 1e-9) * step);

    private static string Number(double value) => value >= 10_000 ? Format.Compact(value) : value.ToString("#,0.###", CultureInfo.InvariantCulture);
}
