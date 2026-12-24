namespace NETWebServer.Bench.Report;

/// <summary>The valid measurements of one run and one form, summarised.</summary>
public sealed class ResultTable(RunFolder run, string form)
{
    /// <summary>nginx has only one form, "reference", and is shown next to every other form.</summary>
    private readonly List<RunRecord> _records =
        [.. RunFolder.ValidRepeats(run.Records).Where(r => r.Form == form || r.Form == "reference")];

    public IReadOnlyList<RunRecord> Records => _records;

    public IReadOnlyList<string> Subjects => [.. _records.Select(r => r.Subject).Distinct().OrderBy(Order)];

    public IEnumerable<string> ScenariosWith(Metric metric)
    {
        ArgumentNullException.ThrowIfNull(metric);
        return _records.Where(r => r.Metrics.ContainsKey(metric.Name)).Select(r => r.Scenario).Distinct();
    }

    /// <param name="scenario">The scenario.</param>
    /// <param name="step">The step, or null for any step that has the metric.</param>
    /// <param name="metric">What to summarise.</param>
    /// <param name="subject">The engine.</param>
    /// <param name="processors">Needed only when a scenario runs with several processor counts.</param>
    public Summary? Get(string scenario, string? step, Metric metric, string subject, int? processors = null)
    {
        ArgumentNullException.ThrowIfNull(metric);
        return Summary.Of([.. _records
            .Where(r => r.Scenario == scenario && (step is null || r.Step == step) && r.Subject == subject
                && (processors is null || r.Processors == processors) && r.Metrics.ContainsKey(metric.Name))
            .Select(r => r.Metrics[metric.Name])]);
    }

    public Comparison Compare(string scenario, string? step, Metric metric, string subject, string other, int? processors = null)
    {
        ArgumentNullException.ThrowIfNull(metric);
        return Comparison.Of(Get(scenario, step, metric, subject, processors), Get(scenario, step, metric, other, processors), metric.HigherIsBetter);
    }

    public static int Order(string subject) => subject switch
    {
        Decision.Own => 0,
        Decision.Kestrel => 1,
        Decision.Hybrid => 2,
        "nginx" => 3,
        _ => 4,
    };
}
