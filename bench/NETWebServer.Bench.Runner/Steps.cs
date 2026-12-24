namespace NETWebServer.Bench.Runner;

/// <summary>One measured step of a repeat, with the time it takes.</summary>
/// <param name="Name">The name in the results, such as max or common50.</param>
/// <param name="Length">Without the pause before it.</param>
/// <param name="Percent">Share of a maximum, for fixed rates.</param>
/// <param name="Common">The maximum is the lowest of all engines, not the engine's own.</param>
/// <param name="Check">A second tool repeats the step of the same name without "_check".</param>
internal sealed record Step(string Name, TimeSpan Length, int Percent = 0, bool Common = false, bool Check = false)
{
    public static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    /// <summary>Tries when the closed-loop maximum has a p99 that is too high.</summary>
    public const int SearchTries = 5;

    private const string CheckSuffix = "_check";

    /// <summary>Everything one repeat of a scenario measures. The second tool runs only in the first repeat.</summary>
    public static IReadOnlyList<Step> Of(Scenario scenario, int repeat)
    {
        TimeSpan length = scenario.Run.Duration;
        switch (scenario.Kind)
        {
            case ScenarioKind.Pipeline:
                return [new Step("max", length)];
            case ScenarioKind.Background:
                return [new Step(LoadedName(scenario.Background), length), new Step("clean", length)];
            case ScenarioKind.Overload:
                return [new Step("overload", length + scenario.OverloadTime)];
            case ScenarioKind.Soak:
                return [new Step("soak", length)];
        }

        List<Step> steps =
        [
            new("max", length),
            .. scenario.Rates.Select(r => new Step($"rate{r}", length, r)),
            .. scenario.CommonRates.Select(r => new Step($"common{r}", length, r, Common: true)),
        ];
        if (repeat == 1)
        {
            steps.Insert(1, new Step("max" + CheckSuffix, length, Check: true));
            if ((steps.Find(s => s.Common) ?? steps.Find(s => s.Percent > 0)) is { } first)
            {
                steps.Insert(steps.IndexOf(first) + 1, first with { Name = first.Name + CheckSuffix, Check = true });
            }
        }

        return steps;
    }

    public static bool NeedsMaximum(Scenario scenario) => scenario.Kind is ScenarioKind.Rate or ScenarioKind.Overload;

    /// <summary>The time for everything, if no engine needs a repeat of a step.</summary>
    public static TimeSpan Estimate(BenchDefinition definition, Func<Scenario, int> candidates)
    {
        TimeSpan start = TimeSpan.FromSeconds(3);
        TimeSpan total = TimeSpan.Zero;
        foreach (Scenario s in definition.Scenarios)
        {
            TimeSpan search = SearchLength(s.Run.Duration) * SearchTries;
            TimeSpan one = NeedsMaximum(s) ? start + s.Run.Warmup + s.Run.Duration + search : TimeSpan.Zero;
            for (int repeat = 1; repeat <= s.Run.Repeat; repeat++)
            {
                one += start + s.Run.Warmup + (s.Kind == ScenarioKind.Rate ? search : TimeSpan.Zero);
                one = Of(s, repeat).Aggregate(one, (sum, step) => sum + step.Length + Pause);
            }

            total += one * candidates(s);
        }

        return total;
    }

    public static TimeSpan SearchLength(TimeSpan duration) => TimeSpan.FromSeconds(Math.Max(1, duration.TotalSeconds / 6));

    private static string LoadedName(Load.BackgroundKind kind) => kind switch
    {
        Load.BackgroundKind.Idle => "idle",
        Load.BackgroundKind.SlowClients => "slow",
        _ => "attack",
    };
}
