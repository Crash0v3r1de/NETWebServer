using System.Net;
using System.Text;

namespace NETWebServer.Bench.Report;

/// <summary>A report as a list of blocks, written once as Markdown and once as HTML.</summary>
internal sealed class Document(string title)
{
    private readonly StringBuilder _markdown = new($"# {title}\n");
    private readonly StringBuilder _html = new($"<h1>{Encode(title)}</h1>\n");

    public void Heading(int level, string text)
    {
        _markdown.Append($"\n{new string('#', level)} {text}\n");
        _html.Append($"<h{level}>{Encode(text)}</h{level}>\n");
    }

    public void Paragraph(string text, bool important = false)
    {
        _markdown.Append(important ? $"\n**{text}**\n" : $"\n{text}\n");
        _html.Append(important ? $"<p class=\"important\">{Encode(text)}</p>\n" : $"<p>{Encode(text)}</p>\n");
    }

    public void Bullets(IEnumerable<string> items)
    {
        _markdown.Append('\n');
        _html.Append("<ul>\n");
        foreach (string item in items)
        {
            _markdown.Append($"- {item}\n");
            _html.Append($"<li>{Encode(item)}</li>\n");
        }

        _html.Append("</ul>\n");
    }

    /// <param name="header">Column titles.</param>
    /// <param name="rows">Cells, as many as there are titles.</param>
    /// <param name="textColumns">How many columns at the start hold text; the others hold numbers.</param>
    public void Table(IReadOnlyList<string> header, IEnumerable<IReadOnlyList<string>> rows, int textColumns)
    {
        _markdown.Append($"\n| {string.Join(" | ", header.Select(Cell))} |\n|{string.Concat(header.Select((_, i) => i < textColumns ? "---|" : "---:|"))}\n");
        _html.Append("<div class=\"scroll\"><table>\n<tr>").AppendJoin("", header.Select((h, i) => $"<th{Class(i)}>{Encode(h)}</th>")).Append("</tr>\n");
        foreach (IReadOnlyList<string> row in rows)
        {
            _markdown.Append($"| {string.Join(" | ", row.Select(Cell))} |\n");
            _html.Append("<tr>").AppendJoin("", row.Select((c, i) => $"<td{Class(i)}>{Encode(c)}</td>")).Append("</tr>\n");
        }

        _html.Append("</table></div>\n");

        string Class(int column) => column < textColumns ? "" : " class=\"n\"";
        static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal);
    }

    /// <summary>Shown only in the HTML report. Every chart must have a table with the same figures nearby.</summary>
    public void Chart(LineChart chart) => _html.Append(chart.ToHtml());

    public string ToMarkdown() => _markdown.ToString();

    public string ToHtml() =>
        $"""
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
        <title>{Encode(title)}</title>
        <style>
        {Style}
        </style>
        </head>
        <body>
        {_html}</body>
        </html>

        """;

    public static string Encode(string text) => WebUtility.HtmlEncode(text);

    private const string Style =
        """
        :root { color-scheme: light dark; --surface: #fff; --ink: #191919; --soft: #666; --grid: #e4e4e4;
          --s0: #257de0; --s1: #f47230; --s2: #00b894; --s3: #f2a600; --s4: #ee7fac; }
        @media (prefers-color-scheme: dark) { :root { --surface: #191919; --ink: #efefef; --soft: #9c9c9c; --grid: #333;
          --s0: #338ced; --s1: #e76624; --s2: #00a888; --s3: #d28e05; --s4: #e24d8b; } }
        body { font: 15px/1.5 system-ui, sans-serif; max-width: 1080px; margin: 2rem auto; padding: 0 1rem; background: var(--surface); color: var(--ink); }
        h2 { margin-top: 2.5rem; } .important { font-weight: 600; border-left: 4px solid var(--ink); padding-left: .8rem; }
        .scroll { overflow-x: auto; } table { border-collapse: collapse; font-size: 13px; margin: .8rem 0; }
        th, td { padding: .3rem .7rem; border-bottom: 1px solid var(--grid); text-align: left; } .n { text-align: right; font-variant-numeric: tabular-nums; }
        figure { margin: 1.2rem 0; } figcaption { font-weight: 600; } svg { width: 100%; max-width: 760px; height: auto; }
        svg text { fill: var(--soft); font-size: 12px; } .grid { stroke: var(--grid); } .hit { fill: transparent; stroke: none; }
        .line { fill: none; stroke-width: 2; stroke-linejoin: round; } .dot { stroke: var(--surface); stroke-width: 2; }
        .legend { display: flex; flex-wrap: wrap; gap: 1rem; font-size: 13px; color: var(--soft); } .key { display: inline-block; width: 14px; height: 3px; margin-right: .4rem; vertical-align: middle; }
        .k0 { background: var(--s0); } .k1 { background: var(--s1); } .k2 { background: var(--s2); } .k3 { background: var(--s3); } .k4 { background: var(--s4); }
        .c0 { stroke: var(--s0); } .c1 { stroke: var(--s1); } .c2 { stroke: var(--s2); } .c3 { stroke: var(--s3); } .c4 { stroke: var(--s4); }
        .f0 { fill: var(--s0); } .f1 { fill: var(--s1); } .f2 { fill: var(--s2); } .f3 { fill: var(--s3); } .f4 { fill: var(--s4); }
        """;
}
