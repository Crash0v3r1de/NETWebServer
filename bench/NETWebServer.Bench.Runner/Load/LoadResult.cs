using NETWebServer.Bench.Report;

namespace NETWebServer.Bench.Runner.Load;

/// <summary>What a load tool measured.</summary>
/// <param name="Tool">The tool's name, shown next to every figure.</param>
/// <param name="Requests">Requests answered with the expected status.</param>
/// <param name="Errors">Requests that failed, not counting those cut off by the end of the run.</param>
/// <param name="Seconds">How long the load lasted.</param>
/// <param name="HistogramCsv">The latency distribution as the tool gives it.</param>
internal sealed record LoadResult(string Tool, long Requests, long Errors, double Seconds, string HistogramCsv)
{
    public const string Oha = "oha";
    public const string Bombardier = "bombardier";
    public const string Raw = "raw";

    /// <summary>Latency and similar figures, by <see cref="Metric"/> name.</summary>
    public Dictionary<string, double> Metrics { get; init; } = [];

    public string ErrorText { get; init; } = "";

    public double Rate => Requests / Seconds;

    public double P99 => Metrics.GetValueOrDefault(Metric.P99.Name, double.PositiveInfinity);
}

/// <summary>One piece of work for a load tool.</summary>
internal sealed record LoadJob(Uri Target, RequestFile Request, int Connections, TimeSpan Duration)
{
    /// <summary>Requests per second, or 0 to send each request as soon as the last one was answered.</summary>
    public double Rate { get; init; }

    public bool NewConnections { get; init; }

    public int BodyBytes { get; init; }

    public bool Chunked { get; init; }

    public int Pipeline { get; init; } = 1;

    /// <summary>Processors that belong to the engine because it runs on this machine too. 0 if it does not, or uses all.</summary>
    public int EngineProcessors { get; init; }
}
