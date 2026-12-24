using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace NETWebServer.Http;

/// <summary>
/// Counts what happens. Counting takes no lock and no memory, because every request does it.
/// Labels come only from the server and its configuration, so clients cannot make this grow.
/// </summary>
public sealed class ServerMetrics
{
    // The places of the counters in each stripe.
    private const int Classes = 0;
    private const int BytesReceived = Classes + 6;
    private const int BytesSent = BytesReceived + 1;
    private const int Ticks = BytesSent + 1;
    private const int Handshakes = Ticks + 1;
    private const int HandshakesFailed = Handshakes + 1;
    private const int Limits = HandshakesFailed + 1;
    private const int Buckets = Limits + 4;

    private static readonly double[] BucketSeconds = [0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10];
    private static readonly long[] BucketTicks = [.. BucketSeconds.Select(s => (long)(s * Stopwatch.Frequency))];
    private static readonly int Size = Buckets + BucketTicks.Length + 1;
    private static readonly string[] ClassNames = ["other", "1xx", "2xx", "3xx", "4xx", "5xx"];

    // One array for each processor, so that they do not wait for each other's caches. Their unused
    // ends keep neighbours in memory apart.
    private readonly long[][] _stripes = [.. Enumerable.Range(0, Math.Clamp(Environment.ProcessorCount, 1, 32)).Select(_ => new long[Size + 16])];
    private volatile Action<MetricsText>[] _sources = [];

    /// <summary>Adds numbers that other parts of the server know. The function runs for each scrape, on any thread.</summary>
    public void AddSource(Action<MetricsText> source) => _sources = [.. _sources, source];

    /// <summary>Counts a finished request.</summary>
    public void Count(HttpExchange exchange)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        long[] stripe = Stripe;
        int status = exchange.Status / 100;
        Interlocked.Increment(ref stripe[Classes + (status is >= 1 and <= 5 ? status : 0)]);
        Interlocked.Add(ref stripe[BytesReceived], exchange.RequestLength);
        Interlocked.Add(ref stripe[BytesSent], exchange.BytesSent);
        long ticks = Stopwatch.GetTimestamp() - exchange.StartTimestamp;
        Interlocked.Add(ref stripe[Ticks], ticks);
        int bucket = 0;
        while (bucket < BucketTicks.Length && ticks > BucketTicks[bucket])
        {
            bucket++;
        }

        Interlocked.Increment(ref stripe[Buckets + bucket]);
        CountLimit(stripe, 0, exchange.RateLimit);
        CountLimit(stripe, 2, exchange.ConnectionLimit);
    }

    public void CountHandshake(bool succeeded) => Interlocked.Increment(ref Stripe[succeeded ? Handshakes : HandshakesFailed]);

    /// <summary>Everything in the text format of Prometheus.</summary>
    public byte[] Write()
    {
        long[] total = new long[Size];
        foreach (long[] stripe in _stripes)
        {
            for (int i = 0; i < total.Length; i++)
            {
                total[i] += Interlocked.Read(ref stripe[i]);
            }
        }

        var text = new MetricsText();
        text.Begin("requests_total", "counter", "Finished requests by class of status.");
        for (int i = 0; i < ClassNames.Length; i++)
        {
            text.Add(total[Classes + i], ("status", ClassNames[i]));
        }

        text.Begin("request_duration_seconds", "histogram", "Time from the first byte of a request until its response was handed to the network.");
        long sum = 0;
        for (int i = 0; i <= BucketSeconds.Length; i++)
        {
            sum += total[Buckets + i];
            string limit = i < BucketSeconds.Length ? BucketSeconds[i].ToString(CultureInfo.InvariantCulture) : "+Inf";
            text.AddPart("_bucket", sum, ("le", limit));
        }

        text.AddPart("_sum", (double)total[Ticks] / Stopwatch.Frequency);
        text.AddPart("_count", sum);
        text.Single("received_bytes_total", "counter", "Bytes of requests, without TLS.", total[BytesReceived]);
        text.Single("sent_bytes_total", "counter", "Bytes of responses, without TLS.", total[BytesSent]);
        text.Begin("tls_handshakes_total", "counter", "TLS handshakes by result.");
        text.Add(total[Handshakes], ("result", "ok"));
        text.Add(total[HandshakesFailed], ("result", "failed"));
        text.Begin("limited_requests_total", "counter", "Requests that a limit delayed or refused.");
        text.Add(total[Limits], ("limit", "requests"), ("result", "delayed"));
        text.Add(total[Limits + 1], ("limit", "requests"), ("result", "refused"));
        text.Add(total[Limits + 3], ("limit", "connections"), ("result", "refused"));
        foreach (Action<MetricsText> source in _sources)
        {
            source(text);
        }

        return text.ToBytes();
    }

    private static void CountLimit(long[] stripe, int offset, LimitStatus status)
    {
        if (status is LimitStatus.Delayed or LimitStatus.Rejected)
        {
            Interlocked.Increment(ref stripe[Limits + offset + (status == LimitStatus.Rejected ? 1 : 0)]);
        }
    }

    private long[] Stripe => _stripes[Thread.GetCurrentProcessorId() % _stripes.Length];
}

/// <summary>Builds the text format of Prometheus.</summary>
public sealed class MetricsText
{
    private const string Prefix = "netwebserver_";

    private readonly StringBuilder _text = new();
    private string _name = "";

    /// <summary>Starts a metric. <see cref="Add"/> gives it values.</summary>
    /// <param name="name">Without the common prefix.</param>
    /// <param name="type"><c>counter</c>, <c>gauge</c> or <c>histogram</c>.</param>
    /// <param name="help">What it means, in one line.</param>
    public void Begin(string name, string type, string help)
    {
        _name = Prefix + name;
        _text.Append(CultureInfo.InvariantCulture, $"# HELP {_name} {help}\n# TYPE {_name} {type}\n");
    }

    public void Add(double value, params ReadOnlySpan<(string Name, string Value)> labels) => AddPart("", value, labels);

    /// <summary>A metric with one value and no labels.</summary>
    public void Single(string name, string type, string help, double value)
    {
        Begin(name, type, help);
        Add(value);
    }

    internal void AddPart(string suffix, double value, params ReadOnlySpan<(string Name, string Value)> labels)
    {
        _text.Append(_name).Append(suffix);
        for (int i = 0; i < labels.Length; i++)
        {
            string text = labels[i].Value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
            _text.Append(i == 0 ? '{' : ',').Append(labels[i].Name).Append("=\"").Append(text).Append('"');
        }

        _text.Append(labels.Length > 0 ? "} " : " ").Append(value.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
    }

    internal byte[] ToBytes() => Encoding.UTF8.GetBytes(_text.ToString());
}
