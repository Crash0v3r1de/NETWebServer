using System.Diagnostics;
using System.Net;
using System.Text;
using NETWebServer.Bench.Common;
using NETWebServer.Bench.Report;
using NETWebServer.Bench.Runner;
using NETWebServer.Bench.Runner.Load;
using NETWebServer.Configuration;

namespace NETWebServer.Bench.Tests;

public sealed class RunnerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nws-bench-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Theory]
    [InlineData("bench.conf")]
    [InlineData("quick.conf")]
    public void The_shipped_definitions_are_valid(string file)
    {
        BenchDefinition definition = BenchDefinition.Load(Path.Combine(AppContext.BaseDirectory, "bench", file));

        // With Host this makes the 20 headers of scenario S3.
        Assert.Contains(definition.Scenarios, s => s.Name == "browser_like" && s.Requests[0].Headers.Count == 19);
        foreach (ScenarioKind kind in Enum.GetValues<ScenarioKind>())
        {
            Assert.Contains(definition.Scenarios, s => s.Kind == kind);
        }

        Assert.True(Step.Estimate(definition, _ => 2) > TimeSpan.Zero);
    }

    [Theory]
    [InlineData("subject cmd;", "must be one of")]
    [InlineData("scenario ../x { kind rate; request r.http; }", "not a valid scenario name")]
    [InlineData("scenario x { kind rate; }", "needs a \"request\"")]
    [InlineData("scenario x { kind background; request r.http; }", "needs \"background\"")]
    [InlineData("scenario x { kind rate; request r.http; rate 50; }", "needs a percentage")]
    [InlineData("scenario x { kind rate; request missing.http; }", "cannot use request file")]
    public void Wrong_definitions_are_refused(string text, string message)
    {
        File.WriteAllText(Path.Combine(_folder, "r.http"), "GET / HTTP/1.1\n");
        string path = Path.Combine(_folder, "bench.conf");
        File.WriteAllText(path, $"bench {{ subject own; {text} }}");
        Assert.Contains(message, Assert.Throws<ConfigException>(() => BenchDefinition.Load(path)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Subject_settings_survive_writing_and_reading()
    {
        var settings = new SubjectSettings { Listen = IPEndPoint.Parse("[::1]:81"), Processors = 3, HeaderTimeout = TimeSpan.FromMilliseconds(1500), Backlog = 7 };
        string path = Path.Combine(_folder, "subject.conf");
        File.WriteAllText(path, settings.ToConfig());
        Assert.Equal(settings.ToConfig(), SubjectSettings.Load(path).ToConfig());
    }

    [Fact]
    public void Histogram_percentiles_are_within_one_percent()
    {
        var histogram = new LatencyHistogram();
        for (int microseconds = 1; microseconds <= 100_000; microseconds++)
        {
            histogram.Record((long)(microseconds / 1e6 * Stopwatch.Frequency));
        }

        Assert.Equal(100_000, histogram.Count);
        foreach (double p in new[] { 1, 50, 90, 99, 99.9 })
        {
            Assert.InRange(histogram.PercentileMs(p), p * 0.99, p * 1.01);
        }
    }

    [Fact]
    public void Histogram_buckets_cover_every_value_in_order()
    {
        int last = 0;
        for (long value = 0; value < 100_000; value++)
        {
            int index = LatencyHistogram.Index(value);
            Assert.InRange(index, last, last + 1);
            Assert.InRange(LatencyHistogram.Middle(index), value * 0.99 - 1, value * 1.01 + 1);
            last = index;
        }

        Assert.True(LatencyHistogram.Index(long.MaxValue) < 128 * 57);
    }

    [Fact]
    public void Recovery_is_found_after_the_overload()
    {
        double[] slots = [.. Enumerable.Repeat(1.0, 20), .. Enumerable.Repeat(90.0, 5), 80, 50, 1.2, 30, .. Enumerable.Repeat(1.1, 20)];
        Assert.Equal(4, Analysis.FindRecovery(slots, 20, 25));
        Assert.Null(Analysis.FindRecovery([.. Enumerable.Repeat(1.0, 20), .. Enumerable.Repeat(90.0, 30)], 20, 25));
    }

    [Theory]
    [InlineData(new[] { 400 }, true, SecurityOutcome.Pass)]
    [InlineData(new int[0], true, SecurityOutcome.Pass)] // closed without an answer
    [InlineData(new[] { 200, 200 }, true, SecurityOutcome.Accepted)]
    [InlineData(new[] { 404 }, true, SecurityOutcome.Accepted)]
    [InlineData(new[] { 400, 200 }, true, SecurityOutcome.Accepted)] // refused, but the connection was used again
    [InlineData(new[] { 200, 200 }, false, SecurityOutcome.Pass)]
    [InlineData(new[] { 400 }, false, SecurityOutcome.Fail)]
    public void Answers_to_malformed_requests_are_judged(int[] statuses, bool refuse, SecurityOutcome expected)
    {
        Assert.Equal(expected, SecurityCheck.Judge(statuses, ended: true, refuse).Outcome);
        Assert.Equal(SecurityOutcome.Hang, SecurityCheck.Judge(statuses, ended: false, refuse).Outcome);
    }

    [Fact]
    public void Security_results_survive_writing_and_reading()
    {
        Assert.DoesNotContain(SecurityCheck.MustRefuse.Concat(SecurityCheck.MustAccept), c => c.Name.Contains(',', StringComparison.Ordinal));
        var result = new SecurityResult("own", "bare", "parsing rules", "Two Host lines", SecurityOutcome.Accepted, "status 200 then 200");
        File.WriteAllText(Path.Combine(_folder, "a.csv"), SecurityResult.Header + "\n" + result.ToCsv());
        Assert.Equal([result], SecurityResult.ReadAll(_folder));
    }

    [Fact]
    public void Slope_of_a_line() => Assert.Equal(3, Analysis.Slope([(0, 1), (1, 4), (2, 7), (3, 10)]), 0.0001);

    [Fact]
    public void Chunked_requests_are_well_formed()
    {
        string text = Encoding.ASCII.GetString(new RequestFile("POST", "/upload", []).ToBytes("h", 20_000, chunked: true));
        Assert.StartsWith("POST /upload HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\n4000\r\nx", text, StringComparison.Ordinal);
        Assert.Contains("x\r\ne20\r\nx", text, StringComparison.Ordinal);
        Assert.EndsWith("x\r\n0\r\n\r\n", text, StringComparison.Ordinal);
        Assert.Equal(20_000, text.Count(c => c == 'x'));
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\nContent-Length: 13\r\n", 200, 13)]
    [InlineData("HTTP/1.1 404 Not Found\r\nDate: x\r\ncontent-length:0\r\n", 404, 0)]
    public void Response_heads_are_read(string head, int status, long length) =>
        Assert.Equal((status, length), RawConnection.ParseHead(Encoding.ASCII.GetBytes(head)));

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("172.31.0.1", true)]
    [InlineData("::ffff:10.0.0.1", true)]
    [InlineData("fd00::1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("::ffff:8.8.8.8", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("0.0.0.0", false)]
    public void Load_goes_only_to_private_addresses(string address, bool allowed) =>
        Assert.Equal(allowed, TargetGuard.IsAllowed(IPAddress.Parse(address)));

    [Fact]
    public void Machine_problems_are_found_in_its_description()
    {
        Assert.Empty(MachineInfo.FindProblems("Open file limit: none\nVirtual machine or WSL: not detected", 60_000));
        Assert.Empty(MachineInfo.FindProblems("Open file limit: 1048576", 60_000));
        string[] problems = [.. MachineInfo.FindProblems("Open file limit: 10240\r\nVirtual machine or WSL: WSL\r\n", 60_000)];
        Assert.Equal(2, problems.Length);
        Assert.StartsWith("only 10240 files", problems[0], StringComparison.Ordinal);
        Assert.StartsWith("it is WSL", problems[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Names_and_addresses_are_removed_from_texts()
    {
        var layout = new Layout(_folder, null);
        var privacy = new Privacy(layout, "192.168.7.7");
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string text = privacy.Clean($"{Environment.MachineName} {home} {home.Replace('\\', '/')} listen 192.168.7.7:18080; {layout.Root}");
        Assert.DoesNotContain(Environment.MachineName, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(home, text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("listen <server>:18080", text, StringComparison.Ordinal);
    }
}
