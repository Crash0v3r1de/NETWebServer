using System.Net;
using System.Net.Sockets;
using System.Text;
using NETWebServer.Bench.Report;
using NETWebServer.Bench.Runner.Load;

namespace NETWebServer.Bench.Tests;

/// <summary>The built-in load client against a small server whose behaviour is known.</summary>
public sealed class RawClientTests
{
    private static readonly byte[] Request = "GET / HTTP/1.1\r\nHost: a\r\n\r\n"u8.ToArray();

    [Fact]
    public async Task SendsAtTheWantedRate()
    {
        SkipOnSharedMachine();
        using var server = new TestServer();
        LoadResult result = await Run(new RawJob(server.Address, [Request], 8, [new RawPhase(TimeSpan.FromSeconds(1), 500)]));

        Assert.Equal(0, result.Errors);
        Assert.InRange(result.Requests, 470, 505);
        Assert.Equal(8, server.Connections);
    }

    [Fact]
    public async Task CountsAPauseOfTheServerForEveryRequestThatWaited()
    {
        SkipOnSharedMachine();

        // One connection and a pause of 300 ms: the requests planned during the pause wait for it too.
        using var server = new TestServer { PauseBeforeRequest = 100, Pause = TimeSpan.FromMilliseconds(300) };
        LoadResult result = await Run(new RawJob(server.Address, [Request], 1, [new RawPhase(TimeSpan.FromSeconds(1), 200)]));

        Assert.Equal(0, result.Errors);
        Assert.InRange(result.Metrics[Metric.Max.Name], 290, 900);
        Assert.InRange(result.Metrics[Metric.P90.Name], 100, 900);
    }

    [Fact]
    public async Task ReadsPipelinedAnswersAndSplitBodies()
    {
        using var server = new TestServer { BodyBytes = 200_000 };
        byte[] batch = [.. Request, .. Request, .. Request, .. Request];
        LoadResult result = await Run(new RawJob(server.Address, [batch], 2, [new RawPhase(TimeSpan.FromMilliseconds(300), 0)]) { Pipeline = 4 });

        Assert.Equal(0, result.Errors);
        Assert.True(result.Requests > 0 && result.Requests % 4 == 0, $"{result.Requests} answers");
    }

    [Fact]
    public async Task OpensANewConnectionForEveryRequest()
    {
        SkipOnSharedMachine();
        using var server = new TestServer();
        LoadResult result = await Run(new RawJob(server.Address, [Request], 4, [new RawPhase(TimeSpan.FromSeconds(1), 50)]) { NewConnections = true });

        Assert.Equal(0, result.Errors);

        // Never more than asked for. A busy machine may manage less.
        Assert.InRange(result.Requests, 25, 52);
        Assert.Equal(result.Requests, server.Connections);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(0)]
    public async Task CountsClosedConnectionsAsErrorsAndGoesOn(int rate)
    {
        SkipOnSharedMachine();
        using var server = new TestServer { CloseAfter = 5 };
        LoadResult result = await Run(new RawJob(server.Address, [Request], 1, [new RawPhase(TimeSpan.FromSeconds(1), rate)]));

        Assert.True(result.Errors > 5, result.ErrorText);
        Assert.True(result.Requests > 15, $"{result.Requests} answers");
    }

    /// <summary>These need steady timing, which a machine shared with others does not have.</summary>
    private static void SkipOnSharedMachine() =>
        Assert.SkipWhen(Environment.GetEnvironmentVariable("NWS_TEST_SHARED_MACHINE") is not null, "The timing of a shared machine is not steady enough.");

    private static Task<LoadResult> Run(RawJob job) => new RawClient(job).RunAsync(TestContext.Current.CancellationToken);

    private sealed class TestServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private int _connections;
        private int _requests;

        public TestServer()
        {
            _listener.Start();
            _ = AcceptAsync();
        }

        public int BodyBytes { get; init; } = 5;

        public int PauseBeforeRequest { get; init; }

        public TimeSpan Pause { get; init; }

        /// <summary>Closes a connection instead of answering once it has had this many answers.</summary>
        public int CloseAfter { get; init; } = int.MaxValue;

        public IPEndPoint Address => (IPEndPoint)_listener.LocalEndpoint;

        public int Connections => Volatile.Read(ref _connections);

        public void Dispose() => _listener.Dispose();

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    Socket client = await _listener.AcceptSocketAsync();
                    Interlocked.Increment(ref _connections);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                // The test is over.
            }
        }

        private async Task ServeAsync(Socket client)
        {
            byte[] answer = [.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {BodyBytes}\r\n\r\n"), .. new byte[BodyBytes]];
            var buffer = new byte[4096];
            int pending = 0;
            int answered = 0;
            using (client)
            {
                try
                {
                    while (await client.ReceiveAsync(buffer) is > 0 and int count)
                    {
                        // Every request has the same length, so counting bytes is enough.
                        for (pending += count; pending >= Request.Length; pending -= Request.Length)
                        {
                            if (answered++ == CloseAfter)
                            {
                                return;
                            }

                            if (Interlocked.Increment(ref _requests) == PauseBeforeRequest)
                            {
                                await Task.Delay(Pause);
                            }

                            await client.SendAsync(answer);
                        }
                    }
                }
                catch (SocketException)
                {
                    // The client ends connections with a reset.
                }
            }
        }
    }
}
