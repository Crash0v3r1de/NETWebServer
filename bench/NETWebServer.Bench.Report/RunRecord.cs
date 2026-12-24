using System.Text.Json;
using System.Text.Json.Serialization;

namespace NETWebServer.Bench.Report;

/// <summary>One measured step of one repeat: a line in <c>runs.jsonl</c>.</summary>
public sealed record RunRecord
{
    public required string Scenario { get; init; }

    /// <summary>The engine: own, kestrel, hybrid or nginx. "kestrel_again" is Kestrel under a second name, to measure noise.</summary>
    public required string Subject { get; init; }

    /// <summary>bare, integrated or reference.</summary>
    public required string Form { get; init; }

    /// <summary>How many processors the subject could use; 0 means all.</summary>
    public int Processors { get; init; }

    /// <summary>What was measured, such as max, rate50 (of the engine's own maximum) or common50 (the same rate for all).</summary>
    public required string Step { get; init; }

    /// <summary>Starts at 1. Repeat 0 is the search for each engine's maximum before the repeats.</summary>
    public int Repeat { get; init; }

    /// <summary>The load tool that produced the latency and throughput figures.</summary>
    public required string Tool { get; init; }

    public DateTime StartedUtc { get; init; }

    /// <summary>Null for a good run; otherwise why it was thrown out.</summary>
    public string? Invalid { get; init; }

    public bool LimitedByNetwork { get; init; }

    public SortedDictionary<string, double> Metrics { get; init; } = new(StringComparer.Ordinal);

    [JsonIgnore]
    public string Name => string.Create(
        System.Globalization.CultureInfo.InvariantCulture, $"{Scenario}-{Subject}-{Form}-p{Processors}-{Step}-r{Repeat}");
}

/// <summary>Facts about the whole run, in <c>run.json</c>.</summary>
public sealed record RunInfo
{
    public required string Version { get; init; }

    /// <summary>windows or linux: the system of the machine the engines ran on.</summary>
    public required string ServerOs { get; init; }

    public bool Quick { get; init; }

    /// <summary>The load came from the same machine as the engines.</summary>
    public bool SameMachine { get; init; }

    /// <summary>Where software that rewrites HTTP was found. Null when it was not tested.</summary>
    public IReadOnlyList<string>? HttpFiltered { get; init; }

    public bool NoiseIgnored { get; init; }

    public int Seed { get; init; }

    /// <summary>Changes when the test definition, program version or list of subjects changes.</summary>
    public required string Fingerprint { get; init; }

    public DateTime StartedUtc { get; init; }

    public DateTime? FinishedUtc { get; init; }

    /// <summary>Scenario names with their titles, in test order.</summary>
    public required IReadOnlyList<ScenarioInfo> Scenarios { get; init; }

    /// <summary>What was left out, and why.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public const string FilterWarning =
        "Software there, probably security software that inspects HTTP, changes requests on their way. Throughput, latency and CPU figures include its cost and can hide differences between engines, and results of security suites sent this way prove nothing. Decide whether to use these results.";

    [JsonIgnore]
    public bool ValidForDecisions => !Quick && !SameMachine && !NoiseIgnored;
}

public sealed record ScenarioInfo(string Name, string Title);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RunRecord))]
[JsonSerializable(typeof(RunInfo))]
internal sealed partial class RunJson : JsonSerializerContext
{
    public static string Line(RunRecord record) => JsonSerializer.Serialize(record, Default.RunRecord);
}
