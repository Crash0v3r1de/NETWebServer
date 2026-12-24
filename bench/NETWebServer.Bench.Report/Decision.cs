namespace NETWebServer.Bench.Report;

public enum AreaVerdict
{
    NoData,
    Equal,
    Better,
    Worse,

    /// <summary>Better in one measure of the area and worse in another.</summary>
    Mixed,
}

public sealed record AreaResult(string System, string Area, string Rival, AreaVerdict Verdict);

public enum SecurityStatus
{
    /// <summary>No suite results were supplied, so step 1 cannot be answered.</summary>
    Unproven,
    Passed,
    RuledOut,
}

/// <summary>
/// The decision rules. They were fixed before any results
/// existed; do not change them to suit a result.
/// </summary>
public sealed class Decision
{
    public const string Own = "own";
    public const string Kestrel = "kestrel";
    public const string Hybrid = "hybrid";
    public const string MainScenario = "browser_like";

    /// <summary>At most this many rounds of fixing and testing again.</summary>
    public const int LastRound = 3;

    private const string Form = "integrated";

    /// <summary>Areas in order of weight. An empty scenario means any scenario that has the metric.</summary>
    private static readonly (string Area, (string Scenario, string Step, Metric Metric)[] Measures)[] Areas =
    [
        ("Memory",
        [
            ("", "", Metric.IdleConnection), (MainScenario, "max", Metric.ActiveConnection), (MainScenario, "max", Metric.PeakPrivate),
        ]),
        ("CPU", [(MainScenario, "common50", Metric.Cpu)]),
        ("Latency", [(MainScenario, "common50", Metric.P99)]),
        ("Throughput", [(MainScenario, "max", Metric.CapacityPerCore)]),
        ("Lean", [(MainScenario, "max", Metric.ProgramSize)]),
    ];

    private Decision(string text, IReadOnlyList<AreaResult> areas, IReadOnlyDictionary<string, SecurityStatus> security)
    {
        Text = text;
        AreaResults = areas;
        Security = security;
    }

    /// <summary>The conclusion, in one paragraph. The project owner decides.</summary>
    public string Text { get; }

    public IReadOnlyList<AreaResult> AreaResults { get; }

    public IReadOnlyDictionary<string, SecurityStatus> Security { get; }

    /// <param name="runs">One finished run per operating system.</param>
    /// <param name="round">1 for the first test, 2 and 3 after fixes.</param>
    public static Decision Of(IReadOnlyList<RunFolder> runs, int round)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var security = new[] { Own, Kestrel, Hybrid }.ToDictionary(e => e, e => StatusOf(e, runs));
        List<AreaResult> areas = [.. runs.SelectMany(run => new[] { Kestrel, Hybrid }
            .Where(rival => Has(run, rival) && Has(run, Own))
            .SelectMany(rival => Areas.Select(a => new AreaResult(run.Info.ServerOs, a.Area, rival, Judge(run, a.Measures, rival)))))];
        return new Decision(Recommend(runs, areas, security, round), areas, security);
    }

    private static string Recommend(
        IReadOnlyList<RunFolder> runs, List<AreaResult> areas, Dictionary<string, SecurityStatus> security, int round)
    {
        if (runs.Any(r => !r.Info.ValidForDecisions))
        {
            return "No conclusion. This was a quick run, a run on one machine, or a run with too much noise, so it is not valid for decisions.";
        }

        if (!runs.All(r => Has(r, Own) && Has(r, Kestrel)))
        {
            return "No conclusion. The integrated forms of our engine and of Kestrel must both be measured first.";
        }

        if (security[Own] == SecurityStatus.RuledOut)
        {
            return security[Hybrid] == SecurityStatus.Passed ? "Our engine is ruled out by step 1 (security). Recommended: the hybrid."
                : security[Kestrel] == SecurityStatus.Passed ? "Our engine is ruled out by step 1 (security) and the hybrid did not pass it. Recommended: Kestrel."
                : "Our engine is ruled out by step 1 (security), and no other engine has passed it. No engine can be recommended.";
        }

        if (security[Own] == SecurityStatus.Unproven)
        {
            return "No conclusion yet. The security suites have not been run for our engine, and step 1 comes before every other result.";
        }

        string scope = runs.Select(r => r.Info.ServerOs).Distinct().Count() < 2
            ? $" Only {runs[0].Info.ServerOs} was tested, so the other system is unproven."
            : "";
        string[] measured = [.. new[] { Kestrel, Hybrid }.Where(r => areas.Any(a => a.Rival == r))];
        string[] rivals = [.. measured.Where(r => security[r] == SecurityStatus.Passed)];
        scope += string.Concat(measured.Except(rivals).Select(r =>
            $" {r} did not pass step 1 (security: {(security[r] == SecurityStatus.RuledOut ? "ruled out" : "unproven")}), so its figures were not used."));
        if (HasOnlyParsing(runs))
        {
            scope += " Step 1 used only the built-in check with malformed requests. Results of fuzzing were not supplied, so it is not complete.";
        }

        if (rivals.Length == 0)
        {
            return "Recommended: keep our engine. No other engine passed step 1, so there was nothing to compare it with." + scope;
        }

        if (areas.Any(a => rivals.Contains(a.Rival) && a.Verdict == AreaVerdict.NoData))
        {
            return "No conclusion. Some of the measurements in step 2 are missing or were thrown out." + scope;
        }

        string[] ahead = [.. rivals.Where(r => areas.Any(a => a.Rival == r && a.Verdict is AreaVerdict.Worse or AreaVerdict.Mixed))];
        if (ahead.Length == 0)
        {
            string reason = areas.Any(a => rivals.Contains(a.Rival) && a.Verdict == AreaVerdict.Better)
                ? "It is better or equal in every area."
                : "There is no clear difference, and it adds no dependency.";
            return $"Recommended: keep our engine. {reason}{scope}";
        }

        string where = string.Join(", ", areas.Where(a => ahead.Contains(a.Rival) && a.Verdict is AreaVerdict.Worse or AreaVerdict.Mixed)
            .Select(a => $"{a.Area.ToLowerInvariant()} against {a.Rival} on {a.System}").Distinct());
        if (round < LastRound)
        {
            return $"Fix and test again (round {round} of {LastRound}). Our engine is clearly worse in: {where}.{scope}";
        }

        // The rounds are used up. The first area with a clear winner decides, so memory and CPU weigh most.
        string? winner = ahead.FirstOrDefault(rival => FirstClear(areas, rival) == AreaVerdict.Worse);
        return winner is null
            ? $"Recommended: keep our engine. The results are mixed, but it is ahead in the first area that differs. It is worse in: {where}.{scope}"
            : $"Recommended: {winner}. After {LastRound - 1} rounds of fixes our engine is still worse in: {where}.{scope}";
    }

    private static AreaVerdict FirstClear(List<AreaResult> areas, string rival)
    {
        foreach ((string area, _) in Areas)
        {
            AreaVerdict[] verdicts = [.. areas.Where(a => a.Rival == rival && a.Area == area).Select(a => a.Verdict)];
            bool better = verdicts.Contains(AreaVerdict.Better);
            bool worse = verdicts.Contains(AreaVerdict.Worse);
            if (better != worse)
            {
                return better ? AreaVerdict.Better : AreaVerdict.Worse;
            }
        }

        return AreaVerdict.Equal;
    }

    private static AreaVerdict Judge(RunFolder run, (string Scenario, string Step, Metric Metric)[] measures, string rival)
    {
        var verdicts = new List<Verdict>();
        foreach ((string scenario, string step, Metric metric) in measures)
        {
            var table = new ResultTable(run, Form);
            string[] scenarios = scenario.Length > 0 ? [scenario] : [.. table.ScenariosWith(metric)];
            verdicts.AddRange(scenarios.Length == 0
                ? [Verdict.NoData]
                : scenarios.Select(s => table.Compare(s, step.Length > 0 ? step : null, metric, Own, rival).Verdict));
        }

        bool better = verdicts.Contains(Verdict.Better);
        bool worse = verdicts.Contains(Verdict.Worse);
        return verdicts.Contains(Verdict.NoData) ? AreaVerdict.NoData
            : better && worse ? AreaVerdict.Mixed
            : better ? AreaVerdict.Better
            : worse ? AreaVerdict.Worse
            : AreaVerdict.Equal;
    }

    private static bool Has(RunFolder run, string subject) => RunFolder.ValidRepeats(run.Records).Any(r => r.Subject == subject && r.Form == Form);

    private static SecurityStatus StatusOf(string subject, IReadOnlyList<RunFolder> runs)
    {
        if (runs.SelectMany(r => r.Security).Any(s => s.Subject == subject && s.Form == Form && s.Disqualifies)
            || runs.SelectMany(r => r.Records).Any(r => r.Subject == subject && r.Form == Form && IsExhausted(r)))
        {
            return SecurityStatus.RuledOut;
        }

        return runs.All(r => r.Security.Any(s => s.Subject == subject && s.Form == Form)) ? SecurityStatus.Passed : SecurityStatus.Unproven;
    }

    /// <summary>Whether the only security results are those of the runner itself.</summary>
    public static bool HasOnlyParsing(IReadOnlyList<RunFolder> runs) => runs.SelectMany(r => r.Security).All(s => s.Suite == SecurityResult.ParsingSuite);

    /// <summary>One attacking client stopped the server from answering most normal requests.</summary>
    public static bool IsExhausted(RunRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        return record.Step == "attack" && record.Invalid is null
            && record.Metrics.TryGetValue("failed_share", out double failed) && failed > 0.5;
    }
}
