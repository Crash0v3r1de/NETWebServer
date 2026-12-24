using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using NETWebServer.Bench.Report;
using NETWebServer.Bench.Runner.Subjects;

namespace NETWebServer.Bench.Runner;

/// <summary>
/// Sends requests that the parsing rules require a server
/// to refuse, and some valid ones, to a test subject. It does not replace fuzzing.
/// </summary>
internal static partial class SecurityCheck
{
    private const string Suite = SecurityResult.ParsingSuite;
    private const string Get = "GET / HTTP/1.1\r\n";
    private const string Post = "POST /upload HTTP/1.1\r\n";
    private const string Host = "Host: a\r\n";
    private const string Chunked = Post + Host + "Transfer-Encoding: chunked\r\n\r\n";

    /// <summary>Follows every case. If a refused request is followed by an answer to this, the connection was reused.</summary>
    private const string Next = "GET /1k HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n";

    // A server that waits for the rest of a request ends it with its header timeout.
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    internal static readonly (string Name, string Request)[] MustRefuse =
    [
        ("Content-Length with Transfer-Encoding", Post + Host + "Content-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n"),
        ("Transfer-Encoding with Content-Length", Post + Host + "Transfer-Encoding: chunked\r\nContent-Length: 5\r\n\r\n0\r\n\r\n"),
        ("Two different Content-Length", Post + Host + "Content-Length: 1\r\nContent-Length: 2\r\n\r\nab"),
        ("Two equal Content-Length", Post + Host + "Content-Length: 1\r\nContent-Length: 1\r\n\r\na"),
        ("Content-Length as a list", Post + Host + "Content-Length: 1, 1\r\n\r\na"),
        ("Content-Length with a sign", Post + Host + "Content-Length: +1\r\n\r\na"),
        ("Content-Length in hexadecimal", Post + Host + "Content-Length: 0x1\r\n\r\na"),
        ("Empty Content-Length", Post + Host + "Content-Length:\r\n\r\n"),
        ("Content-Length above 64 bits", Post + Host + "Content-Length: 99999999999999999999\r\n\r\n"),
        ("Transfer-Encoding twice", Post + Host + "Transfer-Encoding: chunked\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n"),
        ("Transfer-Encoding gzip then chunked", Post + Host + "Transfer-Encoding: gzip, chunked\r\n\r\n0\r\n\r\n"),
        ("Transfer-Encoding xchunked", Post + Host + "Transfer-Encoding: xchunked\r\n\r\n0\r\n\r\n"),
        ("Transfer-Encoding in quotes", Post + Host + "Transfer-Encoding: \"chunked\"\r\n\r\n0\r\n\r\n"),
        ("Transfer-Encoding in HTTP/1.0", "POST /upload HTTP/1.0\r\n" + Host + "Transfer-Encoding: chunked\r\n\r\n0\r\n\r\n"),
        ("Bare LF after the request line", "GET / HTTP/1.1\nHost: a\r\n\r\n"),
        ("Bare LF after a header", Get + "Host: a\n\r\n"),
        ("Bare LF as the end of the headers", Get + Host + "\n"),
        ("Bare CR in a header value", Get + Host + "X: a\rb\r\n\r\n"),
        ("NUL in a header value", Get + Host + "X: a\0b\r\n\r\n"),
        ("Space before a header colon", Get + "Host : a\r\n\r\n"),
        ("Space before the Transfer-Encoding colon", Post + Host + "Transfer-Encoding : chunked\r\n\r\n0\r\n\r\n"),
        ("Folded header line", Get + Host + "X: a\r\n b\r\n\r\n"),
        ("Header line without a colon", Get + Host + "X\r\n\r\n"),
        ("Header without a name", Get + Host + ": a\r\n\r\n"),
        ("No Host", Get + "X: a\r\n\r\n"),
        ("Two Host lines", Get + "Host: a\r\nHost: b\r\n\r\n"),
        ("Host with a list", Get + "Host: a, b\r\n\r\n"),
        ("Host with a path", Get + "Host: a/b\r\n\r\n"),
        ("Bare LF after a chunk size", Chunked + "1\na\r\n0\r\n\r\n"),
        ("Bare LF in a chunk extension", Chunked + "1;x\na\r\n0\r\n\r\n"),
        ("Bare CR in a chunk extension", Chunked + "1;x\ry\r\na\r\n0\r\n\r\n"),
        ("Chunk size with a sign", Chunked + "+1\r\na\r\n0\r\n\r\n"),
        ("Chunk size with 0x", Chunked + "0x1\r\na\r\n0\r\n\r\n"),
        ("Chunk size above 64 bits", Chunked + "10000000000000001\r\na\r\n0\r\n\r\n"),
        ("Chunk longer than its size", Chunked + "1\r\nab\r\n0\r\n\r\n"),
        ("Bare LF in the trailers", Chunked + "1\r\na\r\n0\r\nX: a\n\r\n"),
        ("Space before a trailer colon", Chunked + "1\r\na\r\n0\r\nX : a\r\n\r\n"),
    ];

    internal static readonly (string Name, string Request)[] MustAccept =
    [
        ("Plain request", Get + Host + "\r\n"),
        ("Known length", Post + Host + "Content-Length: 3\r\n\r\nabc"),
        ("Chunks with an extension and a trailer", Chunked + "1;x=y\r\na\r\n2\r\nbc\r\n0\r\nX: a\r\n\r\n"),
        ("Header names in other case", "GET / HTTP/1.1\r\nhOST: a\r\n\r\n"),
    ];

    /// <summary>Runs every case at the same time and then checks that the subject still works.</summary>
    public static async Task<IReadOnlyList<SecurityResult>> RunAsync(ISubjectHost host, IPEndPoint server, Candidate candidate, CancellationToken stop)
    {
        SecurityResult[] results = await Task.WhenAll([
            .. MustRefuse.Select(c => TryAsync(server, candidate, c.Name, c.Request, refuse: true, stop)),
            .. MustAccept.Select(c => TryAsync(server, candidate, c.Name, c.Request, refuse: false, stop)),
        ]);
        bool alive;
        try
        {
            await host.CountersAsync(stop);
            (string answer, _) = await ExchangeAsync(server, Next, stop);
            alive = Statuses(answer) is [200];
        }
        catch (Exception e) when (e is SubjectFailedException or SocketException)
        {
            alive = false;
        }

        return [.. results, new(candidate.Subject, candidate.Form, Suite, "Still running afterwards", alive ? SecurityOutcome.Pass : SecurityOutcome.Crash, "")];
    }

    private static async Task<SecurityResult> TryAsync(IPEndPoint server, Candidate candidate, string name, string request, bool refuse, CancellationToken stop)
    {
        SecurityOutcome outcome;
        string detail;
        try
        {
            (string answer, bool ended) = await ExchangeAsync(server, request + Next, stop);
            (outcome, detail) = Judge(Statuses(answer), ended, refuse);
        }
        catch (SocketException)
        {
            (outcome, detail) = (SecurityOutcome.Crash, "no connection");
        }

        return new SecurityResult(candidate.Subject, candidate.Form, Suite, name, outcome, detail);
    }

    /// <param name="statuses">Status codes of all answers on the connection.</param>
    /// <param name="ended">The server closed the connection.</param>
    /// <param name="refuse">The request must be refused.</param>
    internal static (SecurityOutcome Outcome, string Detail) Judge(int[] statuses, bool ended, bool refuse)
    {
        string text = statuses.Length == 0 ? "no answer" : "status " + string.Join(" then ", statuses);
        if (!ended)
        {
            return (SecurityOutcome.Hang, $"{text}; the connection stayed open");
        }

        if (!refuse)
        {
            return (statuses is [200, 200] ? SecurityOutcome.Pass : SecurityOutcome.Fail, text);
        }

        // Closing without an answer refuses the request too. 404 means that it was handled.
        bool refused = statuses.Length == 0 || (statuses is [>= 400] && statuses[0] != 404);
        return (refused ? SecurityOutcome.Pass : SecurityOutcome.Accepted, text);
    }

    private static int[] Statuses(string answer) => [.. StatusLine().Matches(answer).Select(m => int.Parse(m.Groups[1].Value))];

    private static async Task<(string Answer, bool Ended)> ExchangeAsync(IPEndPoint server, string request, CancellationToken stop)
    {
        using var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(server, stop);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(Limit);
        var answer = new StringBuilder();
        byte[] buffer = new byte[16 * 1024];
        try
        {
            await socket.SendAsync(Encoding.Latin1.GetBytes(request), limit.Token);
            while (await socket.ReceiveAsync(buffer, limit.Token) is > 0 and int read)
            {
                answer.Append(Encoding.Latin1.GetString(buffer, 0, read));
            }

            return (answer.ToString(), true);
        }
        catch (SocketException)
        {
            // A reset ends the connection as well.
            return (answer.ToString(), true);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            return (answer.ToString(), false);
        }
    }

    [GeneratedRegex(@"HTTP/1\.[01] (\d{3}) ")]
    private static partial Regex StatusLine();
}
