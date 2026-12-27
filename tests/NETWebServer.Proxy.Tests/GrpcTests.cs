using System.Net;
using System.Text;
using NETWebServer.Http.Server.Tests;
using NETWebServer.Protocols.Http2;

namespace NETWebServer.Proxy.Tests;

/// <summary>What gRPC needs beyond HTTP/2: lines after the body, and both directions at once.</summary>
public sealed class GrpcTests : ProxyTest
{
    private static TestServer Start(Http2Backend backend, string settings = "", string http = "", string group = "") =>
        Start($"location / {{ grpc_pass grpc://app; {settings} }}", $"http2 on; upstream app {{ server {backend.Address}; {group} }} {http}");

    private static HttpClient Client(TestServer server) => new(new SocketsHttpHandler { UseProxy = false })
    {
        BaseAddress = new Uri($"http://{server.Listener!.Address}"),
        Timeout = TimeSpan.FromSeconds(30),
    };

    private static HttpRequestMessage Call(string path, HttpContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact, Content = content };
        request.Content.Headers.ContentType = new("application/grpc");
        request.Headers.TE.Add(new("trailers"));
        return request;
    }

    [Fact]
    public async Task Passes_a_simple_call_with_its_status()
    {
        await using var backend = new Http2Backend(async c =>
        {
            string body = await c.ReadBodyAsync();
            await c.Head([":status: 200", "content-type: application/grpc"]);
            await c.Data("answer to " + body);
            await c.Head(["grpc-status: 0", "grpc-message: fine", "x-more: 1"], end: true);
        });
        await using TestServer server = Start(backend, http: "log_format l \"$upstream_trailer_grpc_status|$upstream_status\"; access_log grpc.log l;");
        using HttpClient client = Client(server);
        for (int i = 0; i < 3; i++)
        {
            using HttpResponseMessage response = await client.SendAsync(Call("/shop.Orders/Get", new StringContent("question")), TestContext.Current.CancellationToken);
            Assert.Equal("answer to question", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal(["grpc-status: 0", "grpc-message: fine", "x-more: 1"], response.TrailingHeaders.Select(h => $"{h.Key}: {h.Value.Single()}"));
            Assert.False(response.Content.Headers.NonValidated.Contains("Content-Length"));
        }

        Http2Call call = backend.Calls.Last();
        Assert.Equal(("trailers", "application/grpc", "/shop.Orders/Get", "POST"), (call.Header("te"), call.Header("content-type"), call.Header(":path"), call.Header(":method")));
        Assert.Equal(1, backend.Connections);
    }

    [Fact]
    public async Task An_answer_of_only_a_head_stays_one()
    {
        await using var backend = new Http2Backend(c => c.Head([":status: 200", "content-type: application/grpc", "grpc-status: 12"], end: true));
        await using TestServer server = Start(backend);
        using Http2RawClient client = await Http2RawClient.ConnectAsync(server);
        await client.SendAsync(Http2RawClient.Request(1, "/x", "POST"));
        Http.Server.Tests.Frame head = await client.ReadAsync(Http2FrameType.Headers);
        Assert.True(head.Header.Has(Http2Flags.EndStream));
    }

    // The client sends the next part only after the answer to the last one.
    [Fact]
    public async Task Both_directions_work_at_once()
    {
        await using var backend = new Http2Backend(async c =>
        {
            await c.Head([":status: 200", "content-type: application/grpc"]);
            await foreach (byte[] part in c.Input.Reader.ReadAllAsync())
            {
                if (part.Length > 0)
                {
                    await c.Data("<" + Encoding.Latin1.GetString(part) + ">");
                }
            }

            await c.Head(["grpc-status: 0"], end: true);
        });

        // Far shorter than the call, to show that a quiet client is not cut off.
        await using TestServer server = Start(backend, "client_body_timeout 100ms;");
        using HttpClient client = Client(server);
        var content = new Upload();
        using HttpResponseMessage response = await client.SendAsync(Call("/chat", content), HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Stream up = await content.Opened.Task;
        await using Stream down = await response.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken);
        byte[] buffer = new byte[100];
        for (int i = 0; i < 10; i++)
        {
            await Task.Delay(i < 3 ? 300 : 0, TestContext.Current.CancellationToken);
            await up.WriteAsync(Encoding.ASCII.GetBytes($"part {i}"), TestContext.Current.CancellationToken);
            await up.FlushAsync(TestContext.Current.CancellationToken);
            await down.ReadExactlyAsync(buffer.AsMemory(0, 8), TestContext.Current.CancellationToken);
            Assert.Equal($"<part {i}>", Encoding.ASCII.GetString(buffer, 0, 8));
        }

        content.Done.SetResult();
        Assert.Equal(0, await down.ReadAsync(buffer, TestContext.Current.CancellationToken));
        Assert.Equal("0", response.TrailingHeaders.GetValues("grpc-status").Single());
    }

    [Fact]
    public async Task The_server_may_end_a_call_early()
    {
        await using var backend = new Http2Backend(async c =>
        {
            await c.Head([":status: 200", "content-type: application/grpc"]);
            await c.Input.Reader.ReadAsync();
            await c.Head(["grpc-status: 7"], end: true);
        });
        await using TestServer server = Start(backend);
        using HttpClient client = Client(server);
        var content = new Upload();
        using HttpResponseMessage response = await client.SendAsync(Call("/chat", content), HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Stream up = await content.Opened.Task;
        await up.WriteAsync("x"u8.ToArray(), TestContext.Current.CancellationToken);
        await up.FlushAsync(TestContext.Current.CancellationToken);
        Assert.Equal("", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("7", response.TrailingHeaders.GetValues("grpc-status").Single());
        content.Done.SetResult();
        await TestServer.Eventually(() => backend.Open == 0, "the unfinished connection must end");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_client_that_leaves_ends_the_call(bool reset)
    {
        var ended = new TaskCompletionSource();
        await using var backend = new Http2Backend(async c =>
        {
            await c.Head([":status: 200"]);
            await c.ReadBodyAsync();
            ended.SetResult();
        });
        await using TestServer server = Start(backend);
        using Http2RawClient client = await Http2RawClient.ConnectAsync(server);
        await client.SendAsync(Http2RawClient.Request(1, "/chat", "POST", end: false));
        await client.ReadAsync(Http2FrameType.Headers);
        if (reset)
        {
            await client.SendAsync(Http2FrameType.ResetStream, 0, 1, "00000008");
        }
        else
        {
            client.Dispose();
        }

        await ended.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task The_limits_apply()
    {
        await using var backend = new Http2Backend(async c =>
        {
            // An answer that has begun can only be cut off, so the large call gets none before its end.
            if (c.Header(":path") == "/quiet")
            {
                await c.Head([":status: 200"]);
            }

            await c.ReadBodyAsync();
        });
        await using TestServer server = Start(backend, "grpc_read_timeout 300ms; client_max_body_size 20k;");
        using HttpClient client = Client(server);
        using (HttpResponseMessage response = await client.SendAsync(Call("/quiet", new StringContent("x")), HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken))
        {
            await Assert.ThrowsAnyAsync<Exception>(() => response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            await TestServer.Eventually(() => server.ErrorLog.Contains("did not send a response in time", StringComparison.Ordinal), server.ErrorLog);
        }

        var large = new StringContent(new string('x', 100_000));
        using HttpRequestMessage call = Call("/large", large);
        call.Headers.TransferEncodingChunked = true;
        using HttpResponseMessage refused = await client.SendAsync(call, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, refused.StatusCode);
    }

    [Theory]
    [InlineData("0", 1, null)]
    [InlineData("0", 2, "it says that it is not serving")]
    [InlineData("12", 0, "it has no health service of gRPC")]
    public async Task Asks_the_health_service(string status, int result, string? problem)
    {
        await using var backend = new Http2Backend(async c =>
        {
            if (c.Header(":path") != "/grpc.health.v1.Health/Check")
            {
                await c.Reply("ok");
                return;
            }

            Assert.Equal("\0\0\0\0\u0006\n\u0004shop", await c.ReadBodyAsync());
            if (result == 0)
            {
                await c.Head([":status: 200", $"grpc-status: {status}"], end: true);
                return;
            }

            await c.Head([":status: 200"]);
            await c.Data($"\0\0\0\0\u0002\u0008{(char)result}");
            await c.Head([$"grpc-status: {status}"], end: true);
        });
        await using TestServer server = Start(backend, group: "health_check type=grpc grpc_service=shop interval=1s mandatory;");
        using HttpClient client = Client(server);
        if (problem is not null)
        {
            await TestServer.Eventually(() => server.ErrorLog.Contains(problem, StringComparison.Ordinal), server.ErrorLog);
        }

        HttpStatusCode code = 0;
        for (int i = 0; i < 40 && code != HttpStatusCode.OK; i++)
        {
            using HttpResponseMessage response = await client.SendAsync(Call("/", new StringContent("")), TestContext.Current.CancellationToken);
            code = response.StatusCode;
            await Task.Delay(problem is null ? 50 : 5, TestContext.Current.CancellationToken);
        }

        Assert.Equal(problem is null ? HttpStatusCode.OK : HttpStatusCode.BadGateway, code);
    }

    /// <summary>A request body that the test writes while it reads the answer.</summary>
    private sealed class Upload : HttpContent
    {
        public TaskCompletionSource<Stream> Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await stream.FlushAsync();
            Opened.SetResult(stream);
            await Done.Task;
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}
