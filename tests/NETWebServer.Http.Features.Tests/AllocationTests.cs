using NETWebServer.Http.Server.Tests;

namespace NETWebServer.Http.Features.Tests;

/// <summary>Runs alone, because it measures what the whole process allocates.</summary>
[CollectionDefinition(nameof(AllocationTests), DisableParallelization = true)]
[Collection(nameof(AllocationTests))]
public class AllocationTests
{
    [Theory]
    // .NET reuses its object for reading from a file only if the last read has ended completely. On
    // Windows a change of thread sometimes comes first, which adds about 9 bytes for each request.
    [InlineData("open_file_cache max=10;", 16)]
    [InlineData("open_file_cache off;", 2500)]
    public async Task Cached_files_are_sent_without_allocating(string cache, int limit)
    {
#if DEBUG
        Assert.Skip("Debug builds allocate for every async method. Run with -c Release.");
#endif
        await using TestServer server = StaticFilesTests.Start(StaticFilesTests.Site + cache + "keepalive_requests 1000000;", keepAccessLog: false);
        const int Measured = 20_000;
        double least = double.MaxValue;

        // The runtime optimizes code in the background and may finish late, which adds some bytes.
        // What a request really allocates is there every time.
        for (int attempt = 0; attempt < 3 && least >= limit; attempt++)
        {
            var transport = new ReplayTransport("GET /page.html HTTP/1.1\r\nHost: example.com\r\n\r\n"u8.ToArray(), 5_000, 5_000 + Measured, false);
            server.Connections.TryReserve(transport.Client);
            server.Connections.Start(server.Endpoint.Create(transport), transport.Client);
            long bytes = await transport.Allocated.Task.WaitAsync(TimeSpan.FromSeconds(60));
            least = Math.Min(least, bytes / (double)Measured);
        }

        Assert.True(least < limit, $"{least:F1} bytes for each request");
    }
}
