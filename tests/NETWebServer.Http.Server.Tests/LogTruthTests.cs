using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace NETWebServer.Http.Server.Tests;

/// <summary>Compares the access log with what each client really sent, line by line.</summary>
public class LogTruthTests
{
    private const string Settings = """
        client_header_timeout 1500ms;
        keepalive_requests 1000000;
        log_format truth "T|$remote_port|$connection_requests|$request|$http_x_owner|$arg_o|$status";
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
                    await client.SendAsync(Request("/hello", 400, finished: false) + "\r\nBad Name: x\r\n\r\n");
                    break;
                default:
                    await client.SendAsync(Request("/missing", 404, finished: true));
                    client.Socket.Shutdown(System.Net.Sockets.SocketShutdown.Send);
                    break;
            }

            await client.ReadToEndAsync();

            string Request(string path, int status, bool finished)
            {
                string owner = $"client-{id}-{++number}";
                string line = $"GET {path}?o={owner} HTTP/1.1";
                expected.Add($"T|{port}|{number}|{line}|{owner}|{owner}|{status}");
                string head = $"{line}\r\nHost: a\r\nX-Owner: {owner}\r\nAuthorization: secret-{owner}\r\nX-Pad: ";
                string end = finished ? "\r\n\r\n" : "";
                int[] sizes = [0, 0, 4095, 4096, 4097, 8192, 16383, 16384, 16385, 30_000];
                int pad = Math.Max(sizes[random.Next(sizes.Length)] - head.Length - end.Length, 1);
                return head + new string('x', pad) + end;
            }
        });

        string[] logged = [];
        await TestServer.Eventually(
            () => (logged = [.. server.AccessLog.Split('\n').Where(l => l.StartsWith("T|", StringComparison.Ordinal))]).Length >= expected.Count,
            $"{expected.Count} entries were expected");
        Assert.Equal(expected.Order(StringComparer.Ordinal), logged.Order(StringComparer.Ordinal));
        Assert.DoesNotContain("secret-", server.AccessLog, StringComparison.Ordinal);
    }
}
