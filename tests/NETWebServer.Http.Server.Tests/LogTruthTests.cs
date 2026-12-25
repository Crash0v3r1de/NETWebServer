using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NETWebServer.Net;

namespace NETWebServer.Http.Server.Tests;

/// <summary>Compares the access log with what each client really sent, line by line.</summary>
public class LogTruthTests
{
    private const string Settings = """
        client_header_timeout 1500ms;
        keepalive_requests 1000000;
        log_format truth "T|$remote_port|$connection_requests|$request|$http_x_owner|$arg_o|$status|$body_bytes_sent|$request_length|$request_completion";
        access_log access.log truth;
        """;

    /// <summary>
    /// Many clients at once send good, broken, unfinished and pipelined requests, with sizes around
    /// every buffer limit. Each request names its owner twice. The log must hold exactly one entry
    /// for each request, with the right port, position, owner and status, and nothing else.
    /// </summary>
    [Fact]
    public async Task Every_entry_is_true_and_none_is_missing()
    {
        await LocalTraffic.RequireUnalteredAsync();
        await using var server = new TestServer(httpSettings: Settings);
        var expected = new ConcurrentBag<string>();
        await Parallel.ForAsync(0, 600, new ParallelOptions { MaxDegreeOfParallelism = 96 }, async (id, _) =>
        {
            var random = new Random(id);
            using Client client = await server.ConnectAsync();
            int port = ((IPEndPoint)client.Socket.LocalEndPoint!).Port;
            int number = 0;
            for (int round = random.Next(1, 8); round > 0; round--)
            {
                var batch = new StringBuilder();
                int count = random.Next(3) == 0 ? random.Next(2, 6) : 1;
                for (int i = 0; i < count; i++)
                {
                    batch.Append(Request("/hello", 200, finished: true));
                }

                await client.SendAsync(batch.ToString());
                for (int i = 0; i < count; i++)
                {
                    await client.ReadUntilAsync("Hello, World!");
                }
            }

            switch (random.Next(3))
            {
                case 0:
                    // Goes silent in the middle of a head, and is logged after the timeout.
                    await client.SendAsync(Request("/hello", 408, finished: false));
                    break;
                case 1:
                    await client.SendAsync(Request("/hello", 400, finished: false, "\r\nBad Name: x\r\n"));
                    break;
                default:
                    await client.SendAsync(Request("/missing", 404, finished: true));
                    client.Socket.Shutdown(SocketShutdown.Send);
                    break;
            }

            await client.ReadToEndAsync();

            string Request(string path, int status, bool finished, string end = "")
            {
                string owner = $"client-{id}-{++number}";
                string line = $"GET {path}?o={owner} HTTP/1.1";
                string head = $"{line}\r\nHost: a\r\nX-Owner: {owner}\r\nAuthorization: secret-{owner}\r\nX-Pad: ";
                end = finished ? "\r\n\r\n" : end;
                int[] sizes = [0, 0, 4095, 4096, 4097, 8192, 16383, 16384, 16385, 30_000];
                int pad = Math.Max(sizes[random.Next(sizes.Length)] - head.Length - end.Length, 1);
                string request = head + new string('x', pad) + end;
                int body = status switch { 200 => 13, 408 => 0, _ => ErrorPageBytes(status) };
                expected.Add($"T|{port}|{number}|{line}|{owner}|{owner}|{status}|{body}|{request.Length}|{(status == 408 ? "-" : "OK")}");
                return request;
            }
        });

        string[] logged = [];
        await TestServer.Eventually(
            () => (logged = [.. server.AccessLog.Split('\n').Where(l => l.StartsWith("T|", StringComparison.Ordinal))]).Length >= expected.Count,
            $"{expected.Count} entries were expected");
        Assert.Equal(expected.Order(StringComparer.Ordinal), logged.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("secret-", server.AccessLog, StringComparison.Ordinal);
    }

    /// <summary>
    /// The network accepts a limited number of bytes and then fails, at every possible point of
    /// three pipelined requests. Each entry must say how much of its own response was accepted.
    /// </summary>
    [Fact]
    public async Task Entries_never_claim_more_than_was_sent()
    {
        const string Format = """
            keepalive_requests 1000000;
            log_format sent "S|$connection_requests|$status|$bytes_sent|$body_bytes_sent|$request_completion";
            access_log access.log sent;
            """;
        const string Requests = "GET /hello HTTP/1.1\r\nHost: a\r\n\r\nPOST /echo HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n"
            + "3\r\nabc\r\n0\r\n\r\nHEAD /hello HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n";
        int full = await RunAsync(int.MaxValue, false);
        Assert.InRange(full, 300, 1000);
        for (int limit = 0; limit < full; limit++)
        {
            await RunAsync(limit, errorWithBytes: false);
            await RunAsync(limit, errorWithBytes: true);
        }

        static async Task<int> RunAsync(int limit, bool errorWithBytes)
        {
            await using var server = new TestServer(httpSettings: Format, listen: false);
            var transport = new LimitedTransport(Encoding.ASCII.GetBytes(Requests), limit, errorWithBytes);
            server.Connections.TryReserve(transport.Client);
            server.Connections.Start(server.Endpoint.Create(transport), transport.Client);
            string[][] entries = [];
            await TestServer.Eventually(
                () => server.Connections.Count == 0
                    && (entries = [.. server.AccessLog.Split('\n').Where(l => l.StartsWith("S|", StringComparison.Ordinal)).Select(l => l.Split('|'))]).Length > 0,
                "nothing was logged");
            string sent = Encoding.ASCII.GetString(transport.Sent.ToArray());
            Assert.Equal(sent.Length, entries.Sum(e => int.Parse(e[3])));
            int at = 0;
            for (int i = 0; i < entries.Length; i++)
            {
                string part = sent.Substring(at, int.Parse(entries[i][3]));
                at += part.Length;
                int head = part.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                Assert.Equal($"{i + 1}", entries[i][1]);
                Assert.Equal(part.Length == 0 ? "499" : "200", entries[i][2]);
                Assert.Equal(head < 0 ? 0 : part.Length - head - 4, int.Parse(entries[i][4]));
                Assert.Equal(head > 0 && part.EndsWith(i switch { 0 => "Hello, World!", 1 => "\r\n\r\nabc", _ => "\r\n\r\n" }, StringComparison.Ordinal) ? "OK" : "-", entries[i][5]);
            }

            return sent.Length;
        }
    }

    [Theory]
    [InlineData("GET /v HTTP/9.9\r\nGET /next HTTP/1.1\r\n\r\n", "R|GET /v HTTP/9.9|-|505|17")]
    [InlineData("G\"ET /\x1b[2J HTTP/1.1\r\n", "R|G\\x22ET /\\x1B[2J HTTP/1.1|-|400|")]
    [InlineData("HEAD /h HTTP/1.1\r\n\r\n", "R|HEAD /h HTTP/1.1|HTTP/1.1|400|20")]
    public async Task Refused_requests_are_logged_as_they_came(string request, string entry)
    {
        await LocalTraffic.RequireUnalteredAsync();
        await using var server = new TestServer(httpSettings: """
            log_format refused "R|$request|$server_protocol|$status|$request_length|$body_bytes_sent";
            access_log access.log refused;
            """);
        string response = await server.ExchangeAsync(request);
        await TestServer.Eventually(() => server.AccessLog.Contains(entry, StringComparison.Ordinal), server.AccessLog);
        if (request.StartsWith("HEAD", StringComparison.Ordinal))
        {
            Assert.EndsWith("\r\n\r\n", response, StringComparison.Ordinal);
        }
    }

    private static int ErrorPageBytes(int status)
    {
        string title = status == 400 ? "400 Bad Request" : "404 Not Found";
        return $"<!DOCTYPE html>\n<html><head><title>{title}</title></head><body><h1>{title}</h1></body></html>\n".Length;
    }

    /// <summary>Gives the client's bytes, and accepts a limited number in return, a few at a time.</summary>
    private sealed class LimitedTransport : Transport
    {
        private readonly byte[] _input;
        private readonly int _limit;
        private readonly bool _errorWithBytes;
        private int _position;

        public LimitedTransport(byte[] input, int limit, bool errorWithBytes)
        {
            _input = input;
            _limit = limit;
            _errorWithBytes = errorWithBytes;
            Client = ClientAddress.From(new IPEndPoint(IPAddress.Loopback, 1));
            Local = Client;
        }

        public MemoryStream Sent { get; } = new();

        public override ValueTask<IoResult> WaitForDataAsync() => new(new IoResult(0, SocketError.Success));

        public override ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer)
        {
            int count = Math.Min(buffer.Length, _input.Length - _position);
            _input.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return new(new IoResult(count, SocketError.Success));
        }

        public override ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data)
        {
            int count = (int)Math.Min(Math.Min(data.Length, 50), _limit - Sent.Length);
            if (count == 0)
            {
                return new(new IoResult(0, SocketError.ConnectionReset));
            }

            Sent.Write(data.Span[..count]);
            bool last = _errorWithBytes && Sent.Length == _limit;
            return new(new IoResult(count, last ? SocketError.ConnectionReset : SocketError.Success));
        }

        public override ValueTask ShutdownSendAsync() => default;

        public override void AllowBothDirections()
        {
        }

        public override bool IsReadable(out bool ended) => ended = false;

        public override void Close()
        {
        }

        public override void Abort()
        {
        }

        protected override void Dispose(bool disposing)
        {
        }
    }
}
