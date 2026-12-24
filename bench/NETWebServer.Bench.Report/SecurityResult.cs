namespace NETWebServer.Bench.Report;

public enum SecurityOutcome
{
    /// <summary>The request was handled as our rules require.</summary>
    Pass,

    /// <summary>A request was accepted that our rules require to be rejected.</summary>
    Accepted,

    /// <summary>A valid request was refused, or answered wrongly.</summary>
    Fail,
    Crash,
    Hang,
}

/// <summary>One case of a security suite, such as request smuggling, for one subject.</summary>
public sealed record SecurityResult(string Subject, string Form, string Suite, string Case, SecurityOutcome Outcome, string Detail)
{
    public const string FormatDescription =
        """
        parsing-*.csv: what the runner's own check found. Requests that the parsing rules require a
        server to refuse, and a few valid ones. The check is skipped where HTTP traffic is filtered.

        Put the results of other security suites here, one or more .csv files, then run the report again.
        First line:  subject,form,suite,case,result,detail
        result is:   pass, accepted (a request that must be rejected was accepted), fail, crash or hang
        Text must not contain commas or line breaks.

        """;

    /// <summary>The suite name of the runner's own check.</summary>
    public const string ParsingSuite = "parsing rules";

    public const string Header = "subject,form,suite,case,result,detail";

    /// <summary>Whether this result rules an engine out (step 1 of the decision rules).</summary>
    public bool Disqualifies => Outcome is SecurityOutcome.Accepted or SecurityOutcome.Crash or SecurityOutcome.Hang;

    /// <summary>One line of a result file.</summary>
    public string ToCsv() => $"{Subject},{Form},{Suite},{Case},{Outcome.ToString().ToLowerInvariant()},{Detail}\n";

    public static IReadOnlyList<SecurityResult> ReadAll(string folder) =>
        Directory.Exists(folder)
            ? [.. Directory.EnumerateFiles(folder, "*.csv").Order(StringComparer.Ordinal).SelectMany(Read)]
            : [];

    private static IEnumerable<SecurityResult> Read(string path)
    {
        string[] lines = File.ReadAllLines(path);
        if (lines.Length == 0 || lines[0] != Header)
        {
            throw new InvalidDataException($"{path}: the first line must be \"{Header}\"");
        }

        for (int i = 1; i < lines.Length; i++)
        {
            string[] f = lines[i].Split(',');
            if (f.Length != 6 || !Enum.TryParse(f[4], ignoreCase: true, out SecurityOutcome outcome) || !Enum.IsDefined(outcome))
            {
                throw new InvalidDataException($"{path}: line {i + 1} is not valid");
            }

            yield return new SecurityResult(f[0], f[1], f[2], f[3], outcome, f[5]);
        }
    }
}
