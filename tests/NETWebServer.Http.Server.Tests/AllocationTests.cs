namespace NETWebServer.Http.Server.Tests;

/// <summary>The resource target of zero bytes for each keep-alive request.</summary>
public class AllocationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Keep_alive_requests_allocate_nothing(bool asynchronous)
    {
#if DEBUG
        Assert.Skip("Debug builds allocate for every async method. Run with -c Release.");
#endif
        await using var server = new TestServer("keepalive_requests 1000000;", listen: false, keepAccessLog: false);
        const int WarmUp = 5_000;
        const int Measured = 100_000;
        var transport = new ReplayTransport(
            "GET /hello HTTP/1.1\r\nHost: example.com\r\nUser-Agent: test\r\nAccept: */*\r\n\r\n"u8.ToArray(), WarmUp, WarmUp + Measured, asynchronous);
        server.Connections.TryReserve(transport.Client);
        server.Connections.Start(server.Endpoint.Create(transport), transport.Client);
        long bytes = await transport.Allocated.Task.WaitAsync(TimeSpan.FromSeconds(60));

        // The smallest object is 24 bytes, so this proves that requests do not allocate. The rest is
        // the pools growing when the request moves to a thread that has not served one before.
        Assert.True(bytes / (double)Measured < 8, $"{bytes} bytes for {Measured} requests");
    }

    // With ten at once, some answers must wait for the connection, and each of those needs one small object.
    // Alone that is about 25 bytes for each request, and more of them wait on a busy machine.
    [Theory]
    [InlineData(1, 8)]
    [InlineData(10, 128)]
    public async Task Http2_requests_allocate_almost_nothing(int streams, int most)
    {
#if DEBUG
        Assert.Skip("Debug builds allocate for every async method. Run with -c Release.");
#endif
        await using var server = new TestServer("keepalive_requests 1000000;", "http2 on;", listen: false, keepAccessLog: false);
        const int WarmUp = 5_000;
        const int Measured = 100_000;
        var transport = new Http2ReplayTransport(streams, WarmUp, WarmUp + Measured);
        server.Connections.TryReserve(transport.Client);
        server.Connections.Start(server.Endpoint.Create(transport), transport.Client);
        long bytes = await transport.Allocated.Task.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
        TestContext.Current.TestOutputHelper!.WriteLine($"{bytes / (double)Measured:F1} bytes for each request");
        Assert.True(bytes / (double)Measured < most, $"{bytes} bytes for {Measured} requests");
    }
}
