using System.IO.Compression;
using NETWebServer.Bench.Report;

namespace NETWebServer.Bench.Tests;

public sealed class ReportTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nws-bench-").FullName;
    private int _runs;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Quick_and_same_machine_runs_never_lead_to_a_decision()
    {
        Assert.StartsWith("No conclusion", Decide(Run(quick: true)), StringComparison.Ordinal);
        Assert.StartsWith("No conclusion", Decide(Run(sameMachine: true)), StringComparison.Ordinal);
        RunFolder quick = Run(quick: true);
        ReportWriter.Write(quick);
        Assert.Contains("NOT VALID FOR DECISIONS", quick.Read("report.md"), StringComparison.Ordinal);
        Assert.Contains("NOT VALID FOR DECISIONS", quick.Read("report.html"), StringComparison.Ordinal);
    }

    [Fact]
    public void Filtered_traffic_is_the_first_thing_the_report_says()
    {
        RunFolder run = Run();
        run.SetInfo(run.Info with { HttpFiltered = ["on the server machine"] });
        ReportWriter.Write(run);
        string report = run.Read("report.md")!;
        Assert.InRange(report.IndexOf("HTTP traffic is filtered: on the server machine", StringComparison.Ordinal), 0, report.IndexOf("1. Conclusion", StringComparison.Ordinal));

        run.SetInfo(run.Info with { HttpFiltered = [] });
        ReportWriter.Write(run);
        Assert.DoesNotContain("WARNING", run.Read("report.md"), StringComparison.Ordinal);
        Assert.Contains("HTTP traffic is filtered: no.", run.Read("report.md"), StringComparison.Ordinal);
    }

    [Fact]
    public void Equal_or_better_keeps_our_engine()
    {
        Assert.StartsWith("Recommended: keep our engine. There is no clear difference", Decide(Run()), StringComparison.Ordinal);
        Assert.StartsWith("Recommended: keep our engine. It is better or equal", Decide(Run(own: 0.8)), StringComparison.Ordinal);
        Assert.Contains("Only windows was tested", Decide(Run()), StringComparison.Ordinal);
        Assert.DoesNotContain("was tested", Decide(Run(), Run(os: "linux")), StringComparison.Ordinal);
    }

    [Fact]
    public void Worse_means_fix_twice_and_then_the_other_engine()
    {
        RunFolder run = Run(own: 1.3);
        Assert.StartsWith("Fix and test again (round 1 of 3)", Decision.Of([run], 1).Text, StringComparison.Ordinal);
        Assert.StartsWith("Fix and test again (round 2 of 3)", Decision.Of([run], 2).Text, StringComparison.Ordinal);
        Assert.StartsWith("Recommended: kestrel", Decision.Of([run], 3).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Mixed_results_are_decided_by_memory_first()
    {
        // Less memory but more CPU.
        RunFolder run = Run(own: 0.7, ownCpu: 1.5);
        Assert.StartsWith("Fix and test again", Decision.Of([run], 1).Text, StringComparison.Ordinal);
        Assert.StartsWith("Recommended: keep our engine. The results are mixed", Decision.Of([run], 3).Text, StringComparison.Ordinal);
        Assert.StartsWith("Recommended: kestrel", Decision.Of([Run(own: 1.5, ownCpu: 0.5)], 3).Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Security_comes_before_everything_else()
    {
        Assert.StartsWith("No conclusion yet. The security suites", Decide(Run(own: 0.5, security: "")), StringComparison.Ordinal);

        const string Accepted = "own,integrated,smuggling,two lengths,accepted,\n";
        const string Kestrel = "kestrel,integrated,smuggling,two lengths,pass,\n";
        Assert.Contains("Recommended: Kestrel", Decide(Run(own: 0.5, security: Accepted + Kestrel)), StringComparison.Ordinal);
        Assert.Contains("No engine can be recommended", Decide(Run(own: 0.5, security: Accepted)), StringComparison.Ordinal);

        // A hybrid that passes is preferred to Kestrel.
        string both = Accepted + Kestrel + "hybrid,integrated,smuggling,two lengths,pass,\n";
        Assert.Contains("Recommended: the hybrid", Decide(Run(own: 0.5, security: both)), StringComparison.Ordinal);
    }

    [Fact]
    public void The_conclusion_names_engines_that_were_ruled_out()
    {
        string Results(string kestrel, string hybrid) =>
            $"own,integrated,parsing rules,x,pass,\nkestrel,integrated,parsing rules,x,{kestrel},\nhybrid,integrated,parsing rules,x,{hybrid},\n";

        // Kestrel uses less, but does not count.
        string text = Decide(Run(own: 1.5, security: Results("accepted", "accepted")));
        Assert.StartsWith("Recommended: keep our engine. No other engine passed step 1", text, StringComparison.Ordinal);
        Assert.Contains("kestrel did not pass step 1 (security: ruled out)", text, StringComparison.Ordinal);
        Assert.Contains("fuzzing were not supplied", text, StringComparison.Ordinal);

        text = Decide(Run(own: 1.5, security: Results("accepted", "pass")));
        Assert.StartsWith("Fix and test again", text, StringComparison.Ordinal);
        Assert.Contains("against hybrid", text, StringComparison.Ordinal);
        Assert.DoesNotContain("against kestrel", text, StringComparison.Ordinal);
    }

    [Fact]
    public void An_attack_that_stops_normal_traffic_rules_an_engine_out()
    {
        RunFolder run = Run();
        run.Add(Record("slow_headers", "own", "attack", 1, ("failed_share", 0.9)));
        Assert.Equal(SecurityStatus.RuledOut, Decision.Of([run], 1).Security["own"]);
    }

    [Fact]
    public void Missing_measurements_prevent_a_decision() =>
        Assert.StartsWith("No conclusion. Some of the measurements", Decide(Run(skip: Metric.P99.Name)), StringComparison.Ordinal);

    [Fact]
    public void Runs_that_were_thrown_out_are_listed_but_not_counted()
    {
        RunFolder run = Run();
        run.Add(Record("browser_like", "own", "common50", 4, (Metric.P99.Name, 1234)) with { Invalid = "the load machine used 80% of its processors" });
        ReportWriter.Write(run);
        Assert.Contains("| browser_like-own-integrated-p0-common50-r4 | the load machine used 80% of its processors |", run.Read("report.md"), StringComparison.Ordinal);
        Assert.DoesNotContain("1234", run.Read("summary.csv"), StringComparison.Ordinal);
    }

    [Fact]
    public void Html_is_one_file_and_encodes_text()
    {
        RunFolder run = Run();
        run.SetInfo(run.Info with { Notes = ["<script>alert(1)</script>"] });
        ReportWriter.Write(run);
        string html = run.Read("report.html")!;
        Assert.DoesNotContain("<script", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("src=", html, StringComparison.Ordinal);
        Assert.DoesNotContain("href=", html, StringComparison.Ordinal);
        Assert.Contains("<svg", html, StringComparison.Ordinal);
        Assert.DoesNotContain("NaN", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Half_a_line_from_an_interrupted_run_is_dropped()
    {
        RunFolder run = Run();
        int count = run.Records.Count;
        File.AppendAllText(Path.Combine(run.Path, RunFolder.RunsFile), "{\"scenario\":\"brow");

        // The file itself is repaired, so that the next line does not join the broken one.
        RunFolder.Open(run.Path).Add(Record("x", "own", "max", 1));
        Assert.Equal(count + 1, RunFolder.Open(run.Path).Records.Count);
    }

    [Fact]
    public void Archive_is_checked_for_completeness()
    {
        RunFolder run = Run();
        ReportWriter.Write(run);
        Assert.Contains("the run was not finished", run.FindProblems());
        Assert.Contains(run.FindProblems(), p => p.StartsWith("histograms/", StringComparison.Ordinal));
        foreach (RunRecord r in run.Records)
        {
            run.Write($"histograms/{r.Name}.csv", "");
            run.Write($"counters/{r.Name}.csv", "");
        }

        run.Write(RunFolder.EnvironmentFile, "test");
        run.SetInfo(run.Info with { FinishedUtc = DateTime.UtcNow });
        Assert.Empty(run.FindProblems());

        string archive = Path.Combine(_folder, "run.zip");
        RunFolder.Pack(run.Path, archive);
        using ZipArchive zip = ZipFile.OpenRead(archive);
        Assert.NotNull(zip.GetEntry("report.html"));
        Assert.NotNull(zip.GetEntry("security/suite.csv"));
    }

    [Theory]
    [InlineData(1, 0.25)]
    [InlineData(7, 2)]
    [InlineData(40_000, 10_000)]
    [InlineData(0, 1)]
    public void Chart_axes_have_round_steps(double max, double step) => Assert.Equal(step, LineChart.Step(max));

    private static string Decide(params RunFolder[] runs) => Decision.Of(runs, 1).Text;

    /// <summary>A complete run in which our engine uses <paramref name="own"/> times what the others use.</summary>
    private RunFolder Run(
        double own = 1, double? ownCpu = null, bool quick = false, bool sameMachine = false, string os = "windows", string? security = null, string skip = "")
    {
        RunFolder run = RunFolder.Create(Path.Combine(_folder, $"run{++_runs}"), new RunInfo
        {
            Version = "1", ServerOs = os, Quick = quick, SameMachine = sameMachine, Fingerprint = "x",
            Scenarios = [new("browser_like", "S3 Browser-like request"), new("idle_10k", "S7 Idle connections")],
        });
        security ??= string.Concat(new[] { "own", "kestrel", "hybrid" }.Select(s => $"{s},integrated,smuggling,two lengths,pass,\n"));
        if (security.Length > 0)
        {
            run.Write("security/suite.csv", "subject,form,suite,case,result,detail\n" + security);
        }

        foreach (string subject in new[] { "own", "kestrel", "hybrid" })
        {
            for (int repeat = 1; repeat <= 3; repeat++)
            {
                double factor = (subject == "own" ? own : 1) * (1 + repeat * 0.001);
                double cpu = (subject == "own" ? ownCpu ?? own : 1) * (1 + repeat * 0.001);
                Add("idle_10k", "idle", (Metric.IdleConnection.Name, 2000 * factor));
                Add("browser_like", "max", (Metric.ActiveConnection.Name, 9000 * factor), (Metric.PeakPrivate.Name, 5e7 * factor),
                    (Metric.CapacityPerCore.Name, 20_000 / factor), (Metric.Capacity.Name, 80_000 / factor), (Metric.ProgramSize.Name, 6e6));
                Add("browser_like", "common50", (Metric.Cpu.Name, 10 * cpu), (Metric.P99.Name, 2 * factor), (Metric.P50.Name, factor));
                Add("browser_like", "rate50", (Metric.P99.Name, 2 * factor), (Metric.Requests.Name, 40_000));

                void Add(string scenario, string step, params (string Name, double Value)[] metrics) =>
                    run.Add(Record(scenario, subject, step, repeat, [.. metrics.Where(m => m.Name != skip)]));
            }
        }

        return run;
    }

    private static RunRecord Record(string scenario, string subject, string step, int repeat, params (string Name, double Value)[] metrics)
    {
        var record = new RunRecord { Scenario = scenario, Subject = subject, Form = "integrated", Step = step, Repeat = repeat, Tool = "test" };
        foreach ((string name, double value) in metrics)
        {
            record.Metrics[name] = value;
        }

        return record;
    }
}
