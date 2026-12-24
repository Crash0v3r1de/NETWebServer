using System.Net;
using System.Net.Sockets;

namespace NETWebServer.Bench.Runner.Remote;

/// <summary>
/// Finds out whether something between two sockets reads and rewrites HTTP, as some security
/// software does. A request with two Host lines is sent; a filter usually passes on only one. Its
/// work would then be part of every figure.
/// </summary>
internal static class FilterProbe
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    /// <summary>What is sent. It starts like HTTP because filters decide by the first bytes.</summary>
    internal static ReadOnlySpan<byte> Request => "GET /hello HTTP/1.1\r\nHost: a\r\nHost: b\r\n\r\n"u8;

    private static ReadOnlySpan<byte> Same => "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"u8;

    private static ReadOnlySpan<byte> Different => "HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n"u8;

    /// <summary>Tests this machine alone.</summary>
    public static async Task<bool> IsFilteredHereAsync(CancellationToken stop)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        Task answer = AnswerOneAsync(listener, stop);
        bool filtered = await IsFilteredAsync((IPEndPoint)listener.LocalEndPoint!, stop);
        listener.Close();
        await answer;
        return filtered;
    }

    /// <summary>Tests the way to a server that uses <see cref="AnswerAsync"/>.</summary>
    public static async Task<bool> IsFilteredAsync(IPEndPoint server, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(Limit + TimeSpan.FromSeconds(1));
        using var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(server, limit.Token);
        try
        {
            await socket.SendAsync(Request.ToArray(), limit.Token);
            byte[] reply = new byte[Same.Length];
            await new NetworkStream(socket).ReadExactlyAsync(reply, limit.Token);
            return !reply.AsSpan().SequenceEqual(Same);
        }
        catch (Exception e) when (e is IOException or SocketException || (e is OperationCanceledException && !stop.IsCancellationRequested))
        {
            // The connection worked, but the request or the answer did not get through.
            return true;
        }
    }

    /// <summary>Reads the request and tells the other side whether it arrived unchanged.</summary>
    /// <param name="socket">The connection.</param>
    /// <param name="first">What was already read from it.</param>
    /// <param name="stop">Ends the wait.</param>
    public static async Task AnswerAsync(Socket socket, ReadOnlyMemory<byte> first, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(Limit);
        byte[] buffer = new byte[1024];
        first.CopyTo(buffer);
        int length = first.Length;
        try
        {
            while (!buffer.AsSpan(0, length).EndsWith("\r\n\r\n"u8) && length < buffer.Length
                && await socket.ReceiveAsync(buffer.AsMemory(length), limit.Token) is > 0 and int read)
            {
                length += read;
            }
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            // Part of the request was held back, which is an answer too.
        }

        await socket.SendAsync((buffer.AsSpan(0, length).SequenceEqual(Request) ? Same : Different).ToArray(), stop);
    }

    private static async Task AnswerOneAsync(Socket listener, CancellationToken stop)
    {
        try
        {
            using Socket socket = await listener.AcceptAsync(stop);
            await AnswerAsync(socket, default, stop);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // The asking side has its answer already.
        }
    }
}
