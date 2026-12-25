using System.Net;
using System.Text;
using NETWebServer.Http.Access;
using NETWebServer.Http.Gateway;
using NETWebServer.Http.Server.Tests;

namespace NETWebServer.Proxy.Tests;

/// <summary>The gateway in front of other servers: questions, copies and keys go over the network.</summary>
public sealed class GatewayTests : ProxyTest
{
    private static TestServer StartGateway(string settings, string http = "") =>
        new(settings, http, extra: [new ProxyFeature(), new AccessFeature(), new GatewayFeature()]);

    [Fact]
    public async Task Another_server_decides()
    {
        await using var judge = new Backend(c => c.Request.Header("X-Token") switch
        {
            "good" => c.Reply(new string('x', 5000), "X-User: ada\r\n"),
            "bad" => c.Reply("no", "WWW-Authenticate: Bearer realm=\"judge\"\r\n", "401 Unauthorized"),
            "known" => c.Reply("no", "", "403 Forbidden"),
            "broken" => c.Raw("HTTP/1.1 200 OK\r\nContent-Length: 10\r\n\r\nabc"),
            _ => c.Reply("?", "", "302 Found"),
        });
        await using var app = new Backend();
        await using TestServer server = StartGateway(
            $"location / {{ auth_request /judge; auth_request_set $who $upstream_http_x_user; proxy_set_header X-Who $who; proxy_pass http://{app.Address}; }} "
            + $"location = /judge {{ internal; proxy_set_header X-Target $request_uri; proxy_set_header X-Method $request_method; proxy_pass http://{judge.Address}; }}");
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal("ok", Body(await server.ExchangeAsync(Request("/orders?id=1", "X-Token: good\r\nX-Who: root\r\nContent-Length: 4\r\n", "POST", "body"))));
        }

        Assert.Equal(["POST /orders?id=1 HTTP/1.1", "body", "ada"], [app.Last.Line, app.Last.Body, .. app.Last.All("X-Who")]);
        Received question = judge.Last;
        Assert.Equal(["", "/orders?id=1", "POST"], [question.Body, question.Header("X-Target"), question.Header("X-Method")]);
        Assert.StartsWith("GET /judge HTTP/1.1", question.Line, StringComparison.Ordinal);
        Assert.Null(question.Header("Content-Length"));

        string refused = await server.ExchangeAsync(Request("/", "X-Token: bad\r\n"));
        Assert.Equal("401", Status(refused));
        Assert.Contains("WWW-Authenticate: Bearer realm=\"judge\"\r\n", refused, StringComparison.Ordinal);
        Assert.Equal("403", Status(await server.ExchangeAsync(Request("/", "X-Token: known\r\n"))));
        Assert.Equal("500", Status(await server.ExchangeAsync(Request("/", "X-Token: broken\r\n"))));
        Assert.Equal("500", Status(await server.ExchangeAsync(Request("/"))));
        Assert.Equal("404", Status(await server.ExchangeAsync(Request("/judge", "X-Token: good\r\n"))));
        await judge.DisposeAsync();
        Assert.Equal("500", Status(await server.ExchangeAsync(Request("/", "X-Token: good\r\n"))));
        Assert.Equal(2, app.Requests.Count);
    }

    [Fact]
    public async Task Another_server_gets_copies()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var shadow = new Backend(async c =>
        {
            await release.Task;
            await c.Reply(new string('x', 100_000), "", "500 Internal Server Error");
        });
        await using var app = new Backend(c => c.Reply("real"));
        await using TestServer server = StartGateway(
            $"location / {{ mirror /copy; proxy_pass http://{app.Address}; }} location = /copy {{ internal; proxy_pass http://{shadow.Address}$request_uri; }}");

        // The client has its answer although the other server says nothing yet.
        string answer = await server.ExchangeAsync(Request("/a%20b?q=1", "X-A: 1\r\nTransfer-Encoding: chunked\r\n", "PUT", "3\r\nabc\r\n2\r\nde\r\n0\r\n\r\n"));
        Assert.Equal(["200", "real"], [Status(answer), Body(answer)]);
        await TestServer.Eventually(() => shadow.Requests.Count == 1, "no copy");
        Assert.Equal(["PUT /a%20b?q=1 HTTP/1.1", "abcde", "1"], [shadow.Last.Line, shadow.Last.Body, .. shadow.Last.All("X-A")]);
        Assert.Equal(app.Last.Line, shadow.Last.Line);
        release.SetResult();
        await shadow.DisposeAsync();
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal("real", Body(await server.ExchangeAsync(Request("/", "Content-Length: 5\r\n", "PUT", "abcde"))));
        }

        await TestServer.Eventually(() => server.Buffers.Rented == 0, "copies still have buffers");
    }

    [Fact]
    public async Task Calls_of_grpc_need_a_user_too()
    {
        await using var app = new Http2Backend(async c =>
        {
            string body = await c.ReadBodyAsync();
            await c.Head([":status: 200", "content-type: application/grpc"]);
            await c.Data("answer to " + body);
            await c.Head(["grpc-status: 0"], end: true);
        });
        await using var judge = new Backend(c => c.Request.Header("X-Token") == "good" ? c.Reply("") : c.Reply("", "", "403 Forbidden"));
        await using TestServer server = StartGateway(
            $"location / {{ auth_request /judge; grpc_pass grpc://{app.Address}; }} location = /judge {{ internal; proxy_pass http://{judge.Address}; }}", "http2 on;");
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new Uri($"http://{server.Listener!.Address}") };
        foreach (string token in (string[])["good", "bad"])
        {
            using var call = new HttpRequestMessage(HttpMethod.Post, "/shop/Get")
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new StringContent("question", Encoding.ASCII, "application/grpc"),
            };
            call.Headers.Add("X-Token", token);
            using HttpResponseMessage response = await client.SendAsync(call, TestContext.Current.CancellationToken);
            string body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.Equal(token == "good" ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal(token == "good", body == "answer to question");
        }

        Assert.Single(app.Calls);
    }
}
