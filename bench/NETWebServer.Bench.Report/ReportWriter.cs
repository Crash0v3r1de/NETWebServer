using System.Globalization;

namespace NETWebServer.Bench.Report;

/// <summary>Writes the comparison report.</summary>
public static class ReportWriter
{
    /// <summary>Two load tools that differ by more than this must be investigated.</summary>
    private const double ToolTolerance = 0.05;

    private static readonly string[] Forms = ["integrated", "bare"];

    /// <summary>Writes report.md, report.html and summary.csv for one run into its own folder.</summary>
    public static void Write(RunFolder run, int round = 1)
    {
        ArgumentNullException.ThrowIfNull(run);
        run.Write("summary.csv", run.SummaryCsv());
        Document document = Build([run], round);
        run.Write("report.md", document.ToMarkdown());
        run.Write("report.html", document.ToHtml());
    }

    /// <summary>Writes one report over several runs, such as Windows and Linux.</summary>
    public static void WriteCombined(IReadOnlyList<RunFolder> runs, string output, int round)
    {
        ArgumentNullException.ThrowIfNull(runs);
        Directory.CreateDirectory(output);
        Document document = Build(runs, round);
        File.WriteAllText(Path.Combine(output, "report.md"), document.ToMarkdown());
        File.WriteAllText(Path.Combine(output, "report.html"), document.ToHtml());
    }

    private static Document Build(IReadOnlyList<RunFolder> runs, int round)
    {
        var doc = new Document("NETWebServer engine comparison");
        if (runs.Any(r => !r.Info.ValidForDecisions))
        {
            string[] reasons =
            [
                .. runs.Any(r => r.Info.Quick) ? ["a quick run"] : Array.Empty<string>(),
                .. runs.Any(r => r.Info.SameMachine) ? ["load and server on the same machine"] : Array.Empty<string>(),
                .. runs.Any(r => r.Info.NoiseIgnored) ? ["noise above the limit was ignored"] : Array.Empty<string>(),
            ];
            doc.Paragraph($"NOT VALID FOR DECISIONS: {string.Join(", ", reasons)}.", important: true);
        }

        foreach (RunFolder run in runs.Where(r => r.Info.HttpFiltered is { Count: > 0 }))
        {
            doc.Paragraph($"WARNING, {run.Info.ServerOs}: HTTP traffic is filtered: {string.Join(", ", run.Info.HttpFiltered!)}. {RunInfo.FilterWarning}", important: true);
        }

        Decision decision = Decision.Of(runs, round);
        doc.Heading(2, "1. Conclusion");
        doc.Paragraph(decision.Text);
        doc.Paragraph("This is a recommendation. The project owner decides.");
        if (decision.AreaResults.Count > 0)
        {
            doc.Table(
                ["System", "Area", "Our engine against", "Result"],
                decision.AreaResults.Select(a => (string[])[a.System, a.Area, a.Rival, a.Verdict.ToString()]), 4);
        }

        doc.Heading(2, "2. Scorecard");
        doc.Paragraph("Figures are means, with half the width of the 95% confidence interval. A difference counts only if it is over 5% and its interval excludes zero.");
        EachForm(runs, (run, form, table) => Scorecard(doc, run, form, table));

        doc.Heading(2, "3. Latency");
        doc.Paragraph("rateNN is that share of each engine's own maximum. commonNN is the same request rate for every engine. Latency at a fixed rate counts from the time a request should have been sent.");
        EachForm(runs, (run, form, table) => Latency(doc, run, form, table));

        doc.Heading(2, "4. Throughput");
        EachForm(runs, (run, form, table) => Throughput(doc, run, form, table));

        doc.Heading(2, "5. Resources");
        EachForm(runs, (run, form, table) => Resources(doc, run, form, table));

        doc.Heading(2, "6. Security");
        Security(doc, runs, decision);

        doc.Heading(2, "7. Why");
        string[] explanations = [.. runs.Select(r => r.Read("why.md")).OfType<string>()];
        doc.Paragraph("Differences over 10% must be explained with a CPU profile. Write the explanation in why.md in the run folder and create the report again.");
        foreach (string text in explanations)
        {
            doc.Paragraph(text.Trim());
        }

        doc.Bullets(OrNone([.. Differences(runs, d => Math.Abs(d.Comparison.Relative) > 0.10)]));

        doc.Heading(2, "8. Where we lose");
        doc.Bullets(OrNone([.. Differences(runs, d => d.Comparison.Verdict == Verdict.Worse)]));

        doc.Heading(2, "9. Limits of the test");
        foreach (RunFolder run in runs)
        {
            Limits(doc, run);
        }

        return doc;
    }

    private static void Scorecard(Document doc, RunFolder run, string form, ResultTable table)
    {
        const string S3 = Decision.MainScenario;
        List<(string Area, string Title, string Scenario, string? Step, Metric Metric)> rows =
        [
            ("Latency", "p99 at 50% of own maximum, S3", S3, "rate50", Metric.P99),
            ("Latency", "p99 at the same rate, S3", S3, "common50", Metric.P99),
            ("Throughput", "Requests/s per core, S3", S3, "max", Metric.CapacityPerCore),
            ("CPU", "CPU per request, S3", S3, "common50", Metric.Cpu),
            ("Resources", "Allocated per request, S3", S3, "common50", Metric.Allocated),
            ("Resources", "Memory of an idle process", S3, "max", Metric.IdleProcess),
            .. table.ScenariosWith(Metric.IdleConnection).Select(s => ("Resources", $"Memory per idle connection, {s}", s, (string?)null, Metric.IdleConnection)),
            ("Resources", "Memory per active connection, S3", S3, "max", Metric.ActiveConnection),
            ("Resources", "Peak memory, S3", S3, "max", Metric.PeakPrivate),
            ("Lean", "Program size", S3, "max", Metric.ProgramSize),
            ("Lean", "Startup time", S3, "max", Metric.Startup),
        ];

        // Kestrel's second name is a noise check, so it stands in for our engine until ours exists.
        string[] columns = [.. table.Subjects];
        string subject = columns.Contains(Decision.Own) ? Decision.Own : columns.FirstOrDefault(s => s != Decision.Kestrel) ?? Decision.Kestrel;
        doc.Heading(3, $"{run.Info.ServerOs}, {form}");
        doc.Table(
            ["Area", "Metric", .. columns.Select(Name), $"{Name(subject)} vs Kestrel", "Certain?"],
            [
                .. rows.Select(r => (Row: r, Compare: table.Compare(r.Scenario, r.Step, r.Metric, subject, Decision.Kestrel)))
                .Where(r => columns.Any(c => table.Get(r.Row.Scenario, r.Row.Step, r.Row.Metric, c) is not null))
                .Select(r => (string[])
                [
                    r.Row.Area, r.Row.Title,
                    .. columns.Select(c => Format.Mean(table.Get(r.Row.Scenario, r.Row.Step, r.Row.Metric, c), r.Row.Metric.Unit)),
                    Format.Difference(r.Compare), Format.Certain(r.Compare),
                ]),
                .. run.Security.Count == 0 ? [] : (string[][])
                [[
                    "Security", "Malformed requests accepted",
                    .. columns.Select(c => run.Security.Any(s => s.Subject == c && s.Form == form)
                        ? $"{run.Security.Count(s => s.Subject == c && s.Form == form && s.Outcome == SecurityOutcome.Accepted)}" : "-"),
                    "-", "-",
                ]],
            ],
            2);
    }

    private static void Latency(Document doc, RunFolder run, string form, ResultTable table)
    {
        foreach (string scenario in Scenarios(run, table, IsLatency))
        {
            doc.Heading(3, $"{Title(run, scenario)} ({run.Info.ServerOs}, {form})");
            List<RunRecord> records = [.. table.Records.Where(r => r.Scenario == scenario && IsLatency(r))];
            doc.Chart(new LineChart($"p99 against request rate, {scenario}", "Requests per second", "p99, ms", Lines(records.Where(r => r.Step.StartsWith("rate", StringComparison.Ordinal)), r => r.Metrics[Metric.P99.Name])));
            Metric[] shown = [Metric.P50, Metric.P90, Metric.P99, Metric.P999];
            string? step = records.Exists(r => r.Step == "common50") ? "common50" : records.Select(r => r.Step).FirstOrDefault();
            doc.Chart(new LineChart($"Latency distribution, {scenario}, {step}", "Percentile", "ms",
                [.. table.Subjects.Select(s => new Series(Name(s), ResultTable.Order(s), [.. shown.Select((m, i) => (X: (double)i, Y: table.Get(scenario, step, m, s)?.Mean)).Where(p => p.Y is not null).Select(p => (p.X, p.Y!.Value))]))
                    .Where(s => s.Points.Count > 0)])
            { Categories = ["p50", "p90", "p99", "p99.9"] });
            doc.Table(
                ["Step", "Engine", "Tool", "Requests/s", "p50", "p90", "p99", "p99.9", "Maximum", "First byte p99", "Failed"],
                Groups(records).Select(g => (string[])
                [
                    g[0].Step, Name(g[0].Subject), g[0].Tool,
                    .. new[] { Metric.Requests, Metric.P50, Metric.P90, Metric.P99, Metric.P999, Metric.Max, Metric.FirstByte, Metric.Errors }.Select(m => Mean(g, m)),
                ]),
                3);
            if (records.Exists(r => r.Metrics.ContainsKey(Metric.Recovery.Name)))
            {
                doc.Paragraph("Time until p99 was back to normal after the overload ended. An engine that did not recover shows the whole time that was left.");
                doc.Table(
                    ["Engine", "Recovery", "Recovered"],
                    Groups(records.Where(r => r.Metrics.ContainsKey(Metric.Recovery.Name))).Select(g => (string[])
                        [Name(g[0].Subject), Mean(g, Metric.Recovery), $"{g.Count(r => r.Metrics.GetValueOrDefault("recovered") > 0)} of {g.Count}"]),
                    1);
            }
        }
    }

    /// <summary>Latency at full speed only shows how many connections are waiting, so it is left out.</summary>
    private static bool IsLatency(RunRecord record) => record.Metrics.ContainsKey(Metric.P99.Name) && !record.Step.StartsWith("max", StringComparison.Ordinal);

    private static void Throughput(Document doc, RunFolder run, string form, ResultTable table)
    {
        List<RunRecord> records = [.. table.Records.Where(r => r.Step == "max")];
        if (records.Count == 0)
        {
            return;
        }

        doc.Heading(3, $"{run.Info.ServerOs}, {form}");
        foreach (var scenario in records.GroupBy(r => r.Scenario).Where(g => g.Select(r => r.Processors).Distinct().Count() > 1))
        {
            doc.Chart(new LineChart($"Highest rate by processor count, {scenario.Key}", "Processors", "Requests per second",
                [.. scenario.GroupBy(r => r.Subject).Select(g => new Series(Name(g.Key), ResultTable.Order(g.Key),
                    [.. g.GroupBy(r => r.Processors).OrderBy(p => p.Key).Select(p => ((double)p.Key, p.Average(r => r.Metrics.GetValueOrDefault(Metric.Capacity.Name))))]))]));
        }

        doc.Table(
            ["Scenario", "Engine", "Tool", "Processors", "Highest rate, p99 under 10 ms", "Per core", "Without a rate limit", "Body data/s", "New connection, mean", "Limited by network"],
            Groups(records).Select(g => (string[])
            [
                g[0].Scenario, Name(g[0].Subject), g[0].Tool, Processors(g[0]),
                .. new[] { Metric.Capacity, Metric.CapacityPerCore, Metric.Requests, Metric.Bandwidth, Metric.Connect }.Select(m => Mean(g, m)),
                g.Exists(r => r.LimitedByNetwork) ? "yes" : "no",
            ]),
            3);
    }

    private static void Resources(Document doc, RunFolder run, string form, ResultTable table)
    {
        if (table.Records.Count == 0)
        {
            return;
        }

        doc.Heading(3, $"{run.Info.ServerOs}, {form}");
        foreach (var scenario in table.Records.Where(r => r.Step is "soak" or "common50" && r.Repeat == 1).GroupBy(r => (r.Scenario, r.Step))
            .Where(g => g.Key.Step == "soak" || g.Key.Scenario == Decision.MainScenario))
        {
            Series[] memory = [.. scenario.DistinctBy(r => r.Subject).Select(r => new Series(Name(r.Subject), ResultTable.Order(r.Subject), PrivateMemory(run, r))).Where(s => s.Points.Count > 0)];
            doc.Chart(new LineChart($"Memory over time, {scenario.Key.Scenario}, {scenario.Key.Step}, first repeat", "Seconds", "MB", memory));
        }

        Metric[] shown = [Metric.Cpu, Metric.CpuUser, Metric.CpuKernel, Metric.Allocated, Metric.GcCount, Metric.GcPause, Metric.PeakPrivate, Metric.ActiveConnection, Metric.IdleConnection, Metric.IdleConnectionManaged, Metric.LeftOver, Metric.Growth, Metric.Threads, Metric.Handles];
        doc.Table(
            ["Scenario", "Step", "Engine", .. shown.Select(m => m.Title)],
            Groups(table.Records).Select(g => (string[])[g[0].Scenario, g[0].Step, Name(g[0].Subject), .. shown.Select(m => Mean(g, m))]),
            3);
    }

    private static void Security(Document doc, IReadOnlyList<RunFolder> runs, Decision decision)
    {
        bool suitesMissing = Decision.HasOnlyParsing(runs);
        doc.Table(["Engine (integrated)", "Step 1"], decision.Security.Select(s => (string[])[Name(s.Key), s.Value switch
        {
            SecurityStatus.Passed => suitesMissing ? "passed the built-in check; other suites, such as fuzzing, not supplied" : "passed",
            SecurityStatus.RuledOut => "RULED OUT",
            _ => "unproven: no suite results",
        }]), 2);

        foreach (RunFolder run in runs)
        {
            IReadOnlyList<SecurityResult> results = run.Security;
            if (results.Count > 0)
            {
                doc.Table(
                    ["System", "Engine", "Form", "Suite", "Passed", "Cases"],
                    results.GroupBy(r => (r.Subject, r.Form, r.Suite)).Select(g => (string[])
                        [run.Info.ServerOs, Name(g.Key.Subject), g.Key.Form, g.Key.Suite, $"{g.Count(r => r.Outcome == SecurityOutcome.Pass)}", $"{g.Count()}"]),
                    4);
                doc.Paragraph("Requests accepted that must be rejected, crashes and hangs:");
                doc.Bullets(OrNone([.. results.Where(r => r.Disqualifies).Select(r => $"{Name(r.Subject)} ({r.Form}), {r.Suite}: {r.Case}: {r.Outcome.ToString().ToLowerInvariant()}. {r.Detail}")]));
            }

            List<RunRecord> attacks = [.. RunFolder.ValidRepeats(run.Records).Where(r => r.Step is "attack" or "slow" || (r.Step == "clean" && r.Metrics.ContainsKey(Metric.P99.Name)))];
            if (attacks.Count > 0)
            {
                doc.Paragraph($"Normal traffic without (clean) and with an attack or slow clients, {run.Info.ServerOs}:");
                doc.Table(
                    ["Scenario", "Step", "Engine", "Form", "p99", "p99.9", "Failed", "CPU cores used", "Peak memory", "Attack actions", "Refused or closed"],
                    Groups(attacks).Select(g => (string[])
                    [
                        g[0].Scenario, g[0].Step, Name(g[0].Subject), g[0].Form,
                        .. new[] { Metric.P99, Metric.P999, Metric.Errors, Metric.CpuShare, Metric.PeakPrivate, new("background_actions", "", ""), new("background_refused", "", "") }.Select(m => Mean(g, m)),
                    ]),
                    4);
            }
        }
    }

    private static void Limits(Document doc, RunFolder run)
    {
        doc.Heading(3, $"{run.Info.ServerOs}, version {run.Info.Version}");
        var limits = new List<string>(run.Info.Notes);
        if (run.Info.FinishedUtc is null)
        {
            limits.Add("The run was not finished.");
        }

        if (run.Info.SameMachine)
        {
            limits.Add("The load tools used the same processors as the engines, so the limits on load machine use were not applied.");
        }

        limits.Add("HTTP traffic is filtered: " + (run.Info.HttpFiltered is not { } places ? "not tested." : places.Count == 0 ? "no." : $"yes, {string.Join(", ", places)}."));
        limits.AddRange(run.Records.Where(r => r.LimitedByNetwork).Select(r => $"{r.Scenario} was limited by the network.").Distinct());
        limits.Add("Objects per request, context switches and system calls per request, and build time are not measured.");
        doc.Bullets(limits);

        string[][] checks = [.. ToolChecks(run)];
        if (checks.Length > 0)
        {
            doc.Paragraph("Two load tools on the same step. If they are more than 5% apart, find out why before using either figure.");
            doc.Table(["Scenario", "Engine", "Form", "Metric", "Agree?", "Processors", "First tool", "Second tool", "Difference"], checks, 5);
        }

        RunRecord[] thrownOut = [.. run.Records.Where(r => r.Invalid is not null)];
        doc.Paragraph($"Runs thrown out: {thrownOut.Length} of {run.Records.Count}.");
        if (thrownOut.Length > 0)
        {
            doc.Table(["Run", "Reason"], thrownOut.Select(r => (string[])[r.Name, r.Invalid!]), 2);
        }
    }

    /// <summary>Compares the figures of a second tool with those of the first for the same step.</summary>
    private static IEnumerable<string[]> ToolChecks(RunFolder run)
    {
        foreach (RunRecord check in run.Records.Where(r => r.Step.EndsWith("_check", StringComparison.Ordinal) && r.Invalid is null))
        {
            RunRecord? first = run.Records.FirstOrDefault(r => r.Repeat == check.Repeat && r.Scenario == check.Scenario && r.Subject == check.Subject
                && r.Form == check.Form && r.Processors == check.Processors && r.Step == check.Step[..^"_check".Length] && r.Invalid is null);
            if (first is null)
            {
                continue;
            }

            Metric metric = check.Step.StartsWith("max", StringComparison.Ordinal) ? Metric.Requests : Metric.P99;
            if (first.Metrics.TryGetValue(metric.Name, out double a) && check.Metrics.TryGetValue(metric.Name, out double b) && a > 0)
            {
                double difference = b / a - 1;
                yield return
                [
                    check.Scenario, Name(check.Subject), check.Form, metric.Title, Math.Abs(difference) > ToolTolerance ? "NO" : "yes",
                    Processors(check), $"{first.Tool} {Format.Value(a, metric.Unit)}", $"{check.Tool} {Format.Value(b, metric.Unit)}",
                    string.Create(CultureInfo.InvariantCulture, $"{difference:+0%;-0%;0%}"),
                ];
            }
        }
    }

    private static IEnumerable<string> Differences(IReadOnlyList<RunFolder> runs, Func<(Metric Metric, Comparison Comparison), bool> include)
    {
        foreach (RunFolder run in runs)
        {
            foreach (string form in Forms)
            {
                var table = new ResultTable(run, form);
                foreach (var step in table.Records.Where(r => r.Subject == Decision.Own && !r.Step.EndsWith("_check", StringComparison.Ordinal)).GroupBy(r => (r.Scenario, r.Step, r.Processors)))
                {
                    foreach (Metric metric in Metric.All.Where(m => step.Any(r => r.Metrics.ContainsKey(m.Name))))
                    {
                        // At a share of each engine's own maximum the rates differ, so only latency can be compared.
                        if (step.Key.Step.StartsWith("rate", StringComparison.Ordinal) && metric.Unit != "ms")
                        {
                            continue;
                        }

                        Comparison comparison = table.Compare(step.Key.Scenario, step.Key.Step, metric, Decision.Own, Decision.Kestrel, step.Key.Processors);
                        if (comparison.Verdict is Verdict.Better or Verdict.Worse && include((metric, comparison)))
                        {
                            yield return $"{run.Info.ServerOs}, {form}, {step.Key.Scenario}, {step.Key.Step}: {metric.Title.ToLowerInvariant()} {Format.Difference(comparison)} against Kestrel, {comparison.Verdict.ToString().ToLowerInvariant()}";
                        }
                    }
                }
            }
        }
    }

    private static void EachForm(IReadOnlyList<RunFolder> runs, Action<RunFolder, string, ResultTable> write)
    {
        foreach (RunFolder run in runs)
        {
            foreach (string form in Forms)
            {
                var table = new ResultTable(run, form);
                if (table.Records.Any(r => r.Form == form))
                {
                    write(run, form, table);
                }
            }
        }
    }

    private static IEnumerable<string> Scenarios(RunFolder run, ResultTable table, Func<RunRecord, bool> include) =>
        run.Info.Scenarios.Select(s => s.Name).Where(name => table.Records.Any(r => r.Scenario == name && include(r)));

    /// <summary>The repeats of each step, in the order of the report: by scenario, step and engine.</summary>
    private static IEnumerable<List<RunRecord>> Groups(IEnumerable<RunRecord> records) => records
        .GroupBy(r => r.Scenario)
        .SelectMany(s => s.GroupBy(r => (r.Step, r.Processors, r.Subject, r.Form, r.Tool))
            .OrderBy(g => g.Key.Processors).ThenBy(g => g.Key.Step, StringComparer.Ordinal).ThenBy(g => ResultTable.Order(g.Key.Subject)))
        .Select(g => g.ToList());

    private static List<Series> Lines(IEnumerable<RunRecord> records, Func<RunRecord, double> y) =>
        [.. records.GroupBy(r => r.Subject).OrderBy(g => ResultTable.Order(g.Key)).Select(g => new Series(Name(g.Key), ResultTable.Order(g.Key),
            [.. g.GroupBy(r => r.Step).Select(s => (X: s.Average(r => r.Metrics.GetValueOrDefault(Metric.Requests.Name)), Y: s.Average(y))).OrderBy(p => p.X)]))];

    private static List<(double X, double Y)> PrivateMemory(RunFolder run, RunRecord record)
    {
        string[] lines = (run.Read($"counters/{record.Name}.csv") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);

        // A chart does not need more points than it has pixels.
        int skip = 1 + lines.Length / 400;
        return [.. lines.Skip(1).Where((_, i) => i % skip == 0).Select(l => l.Split(','))
            .Select(f => (double.Parse(f[0], CultureInfo.InvariantCulture), double.Parse(f[1], CultureInfo.InvariantCulture) / (1 << 20)))];
    }

    private static string Mean(List<RunRecord> group, Metric metric) =>
        Format.Mean(Summary.Of([.. group.Where(r => r.Metrics.ContainsKey(metric.Name)).Select(r => r.Metrics[metric.Name])]), metric.Unit);

    private static string Processors(RunRecord record) => record.Processors == 0 ? "all" : $"{record.Processors}";

    private static string Title(RunFolder run, string scenario) => run.Info.Scenarios.FirstOrDefault(s => s.Name == scenario)?.Title ?? scenario;

    private static string Name(string subject) => subject switch
    {
        Decision.Own => "Ours",
        Decision.Kestrel => "Kestrel",
        Decision.Hybrid => "Hybrid",
        "kestrel_again" => "Kestrel again",
        _ => subject,
    };

    private static IEnumerable<string> OrNone(List<string> items) => items.Count > 0 ? items : ["None."];
}
