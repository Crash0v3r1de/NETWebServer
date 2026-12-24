using System.Net;
using System.Net.Sockets;

namespace NETWebServer.Http.Server.Tests;

/// <summary>
/// Some security software reads and rewrites HTTP between programs, also on the loopback address.
/// It can drop a duplicate header or resize chunks before the server or the client sees them. A
/// test about exact bytes would then test that software, so it is skipped with this reason.
/// </summary>
internal static class LocalTraffic
{
    private static readonly Lazy<Task<bool>> Altered = new(ProbeAsync);

    public static async Task RequireUnalteredAsync() =>
        Assert.SkipWhen(await Altered.Value, "Software on this machine rewrites HTTP on the loopback address.");

    private static async Task<bool> ProbeAsync()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var client = new Client(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp));
        await client.Socket.ConnectAsync(listener.LocalEndPoint!);
        using var server = new Client(await listener.AcceptAsync());

        const string request = "GET / HTTP/1.1\r\nHost: a\r\nHost: b\r\n\r\n";
        const string response = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n1\r\na\r\n1\r\nb\r\n0\r\n\r\n";
        await client.SendAsync(request);
        bool sameRequest = await server.ReadUntilAsync("\r\n\r\n") == request;
        await server.SendAsync(response);
        server.Socket.Shutdown(SocketShutdown.Send);
        return !sameRequest || await client.ReadToEndAsync() != response;
    }
}
