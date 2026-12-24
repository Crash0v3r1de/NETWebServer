using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using NETWebServer.Bench.Report;

namespace NETWebServer.Bench.Runner.Load;

/// <summary>Runs oha and bombardier. Neither uses our code or Kestrel's.</summary>
internal sealed class ExternalTools(string folder, string workFolder)
{
    private readonly string? _oha = Find(folder, LoadResult.Oha);
    private readonly string? _bombardier = Find(folder, LoadResult.Bombardier);

    public bool HasOha => _oha is not null;

    public bool HasBombardier => _bombardier is not null;

    /// <summary>
    /// At a fixed rate, <c>--latency-correction</c> measures from the time a request should have been
    /// sent, so a stalled server cannot hide its delay by holding back the next requests.
    /// </summary>
    public async Task<LoadResult> OhaAsync(LoadJob job, CancellationToken stop)
    {
        List<string> args =
        [
            "-z", Seconds(job.Duration), "-c", $"{job.Connections}", "-t", "10s",
            "--no-tui", "--no-color", "--disable-compression", "--output-format", "json", "-m", job.Request.Method,
        ];
        if (job.Rate > 0)
        {
            args.AddRange(["-q", Invariant(job.Rate), "--latency-correction"]);
        }

        if (job.NewConnections)
        {
            args.Add("--disable-keepalive");
        }

        if (job.BodyBytes > 0)
        {
            args.AddRange(["-D", BodyFile(job.BodyBytes)]);
        }

        foreach ((string name, string value) in job.Request.Headers)
        {
            args.AddRange(["-H", $"{name}: {value}"]);
        }

        args.Add(new Uri(job.Target, job.Request.Path).ToString());
        using JsonDocument json = await RunAsync(_oha!, args, job, stop);
        JsonElement root = json.RootElement;
        double seconds = root.GetProperty("summary").GetProperty("total").GetDouble();
        long good = 0;
        long errors = 0;
        foreach (JsonProperty status in root.GetProperty("statusCodeDistribution").EnumerateObject())
        {
            if (status.Name == "200")
            {
                good += status.Value.GetInt64();
            }
            else
            {
                errors += status.Value.GetInt64();
            }
        }

        var text = new List<string>();
        foreach (JsonProperty error in root.GetProperty("errorDistribution").EnumerateObject())
        {
            // Requests under way when the time is up are not failures.
            if (error.Name != "aborted due to deadline")
            {
                errors += error.Value.GetInt64();
                text.Add($"{error.Value.GetInt64()} x {error.Name}");
            }
        }

        JsonElement times = root.GetProperty("latencyPercentiles");
        var metrics = new Dictionary<string, double>();
        Add(metrics, Metric.P50, times, "p50", 1000);
        Add(metrics, Metric.P90, times, "p90", 1000);
        Add(metrics, Metric.P99, times, "p99", 1000);
        Add(metrics, Metric.P999, times, "p99.9", 1000);
        Add(metrics, Metric.Max, root.GetProperty("summary"), "slowest", 1000);
        Add(metrics, Metric.FirstByte, root.GetProperty("firstBytePercentiles"), "p99", 1000);
        Add(metrics, Metric.Connect, root.GetProperty("details").GetProperty("DNSDialup"), "average", 1000);

        var csv = new StringBuilder("percentile,latency_ms\n");
        foreach (JsonProperty p in times.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Number))
        {
            csv.Append(CultureInfo.InvariantCulture, $"{p.Name},{p.Value.GetDouble() * 1000:0.######}\n");
        }

        return new LoadResult(LoadResult.Oha, good, errors, seconds, csv.ToString()) { Metrics = metrics, ErrorText = string.Join("; ", text) };
    }

    /// <summary>
    /// bombardier has no latency correction, so it is used only without a rate, to check that the
    /// other tools reach the same number of requests per second.
    /// </summary>
    public async Task<LoadResult> BombardierAsync(LoadJob job, CancellationToken stop)
    {
        List<string> args =
        [
            "-d", Seconds(job.Duration), "-c", $"{job.Connections}", "-t", "10s", "-l", "-o", "json", "-p", "r", "-m", job.Request.Method,
        ];
        if (job.BodyBytes > 0)
        {
            args.AddRange(["-f", BodyFile(job.BodyBytes)]);
            if (job.Chunked)
            {
                args.Add("-s");
            }
        }

        foreach ((string name, string value) in job.Request.Headers)
        {
            args.AddRange(["-H", $"{name}: {value}"]);
        }

        if (job.NewConnections)
        {
            args.AddRange(["-H", "Connection: close"]);
        }

        args.Add(new Uri(job.Target, job.Request.Path).ToString());
        using JsonDocument json = await RunAsync(_bombardier!, args, job, stop);
        JsonElement result = json.RootElement.GetProperty("result");
        long good = result.GetProperty("req2xx").GetInt64();
        long errors = new[] { "req1xx", "req3xx", "req4xx", "req5xx", "others" }.Sum(n => result.GetProperty(n).GetInt64());
        JsonElement latency = result.GetProperty("latency");
        JsonElement times = latency.GetProperty("percentiles");
        var metrics = new Dictionary<string, double>();
        Add(metrics, Metric.P50, times, "50", 0.001);
        Add(metrics, Metric.P90, times, "90", 0.001);
        Add(metrics, Metric.P99, times, "99", 0.001);
        Add(metrics, Metric.Max, latency, "max", 0.001);

        var csv = new StringBuilder("percentile,latency_ms\n");
        foreach (JsonProperty p in times.EnumerateObject())
        {
            csv.Append(CultureInfo.InvariantCulture, $"p{p.Name},{p.Value.GetDouble() / 1000:0.######}\n");
        }

        return new LoadResult(LoadResult.Bombardier, good, errors, result.GetProperty("timeTakenSeconds").GetDouble(), csv.ToString()) { Metrics = metrics };
    }

    private static async Task<JsonDocument> RunAsync(string program, List<string> args, LoadJob job, CancellationToken stop)
    {
        var info = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        args.ForEach(info.ArgumentList.Add);
        using Process process = Process.Start(info)!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(job.Duration + TimeSpan.FromSeconds(30));
        try
        {
            Task<string> output = process.StandardOutput.ReadToEndAsync(limit.Token);
            Task<string> error = process.StandardError.ReadToEndAsync(limit.Token);
            await process.WaitForExitAsync(limit.Token);
            return process.ExitCode == 0
                ? JsonDocument.Parse(await output)
                : throw new LoadToolException($"{Path.GetFileName(program)} failed: {(await error).Trim()}");
        }
        catch (JsonException e)
        {
            throw new LoadToolException($"{Path.GetFileName(program)} gave unreadable output: {e.Message}");
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            throw new LoadToolException($"{Path.GetFileName(program)} did not finish in time");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
    }

    private static void Add(Dictionary<string, double> metrics, Metric metric, JsonElement parent, string name, double scale)
    {
        // The value is null when no request succeeded.
        if (parent.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number)
        {
            metrics[metric.Name] = value.GetDouble() * scale;
        }
    }

    private string BodyFile(int bytes)
    {
        string path = Path.Combine(workFolder, $"body-{bytes}.bin");
        if (!File.Exists(path))
        {
            File.WriteAllBytes(path, RequestFile.Body(bytes));
        }

        return path;
    }

    private static string? Find(string folder, string name)
    {
        string path = Path.Combine(folder, OperatingSystem.IsWindows() ? name + ".exe" : name);
        return File.Exists(path) ? path : null;
    }

    private static string Seconds(TimeSpan time) => $"{(long)time.TotalMilliseconds}ms";

    private static string Invariant(double rate) => Math.Max(1, Math.Round(rate)).ToString(CultureInfo.InvariantCulture);
}

/// <summary>A load tool did not work. The run is thrown out, not blamed on the engine.</summary>
internal sealed class LoadToolException(string message) : Exception(message);
