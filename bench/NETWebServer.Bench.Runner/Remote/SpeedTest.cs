using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace NETWebServer.Bench.Runner.Remote;

/// <summary>Speed actually reached between the machines, in bits per second.</summary>
/// <param name="ToLoadMachine">From server to load machine.</param>
/// <param name="ToServer">From load machine to server.</param>
/// <param name="HttpFiltered">Something on the way reads and rewrites HTTP.</param>
internal sealed record LinkSpeed(double ToLoadMachine, double ToServer, bool HttpFiltered)
{
    public double Slowest => Math.Min(ToLoadMachine, ToServer);
}

/// <summary>Plain TCP in one direction and then the other, on the port the subjects use.</summary>
internal static class SpeedTest
{
    public const int Port = 18080;

    private const int Streams = 8;
    private const byte Download = (byte)'D';

    private static readonly TimeSpan Length = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan OpenFor = TimeSpan.FromSeconds(30);

    /// <summary>Opens the port for one test from one address, then closes it.</summary>
    public static int Serve(IPAddress address, IPAddress from, CancellationToken stop)
    {
        var listener = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(address, Port));
        listener.Listen(Streams);
        _ = ServeAsync(listener, from, stop);
        return Port;
    }

    public static async Task<LinkSpeed> MeasureAsync(IPEndPoint server, CancellationToken stop) =>
        new(await MeasureAsync(server, download: true, stop), await MeasureAsync(server, download: false, stop), await FilterProbe.IsFilteredAsync(server, stop));

    private static async Task ServeAsync(Socket listener, IPAddress from, CancellationToken stop)
    {
        using (listener)
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
        {
            limit.CancelAfter(OpenFor);
            try
            {
                var streams = new List<Task>();
                while (streams.Count < 2 * Streams + 1)
                {
                    Socket socket = await listener.AcceptAsync(limit.Token);
                    if (!((IPEndPoint)socket.RemoteEndPoint!).Address.Equals(from))
                    {
                        socket.Dispose();
                        continue;
                    }

                    streams.Add(ServeOneAsync(socket, limit.Token));
                }

                listener.Close();
                await Task.WhenAll(streams);
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // The load machine reports a failed test.
            }
        }
    }

    private static async Task ServeOneAsync(Socket socket, CancellationToken stop)
    {
        using (socket)
        {
            byte[] buffer = new byte[256 * 1024];
            try
            {
                if (await socket.ReceiveAsync(buffer.AsMemory(0, 1), stop) != 1)
                {
                    return;
                }

                if (buffer[0] == FilterProbe.Request[0])
                {
                    await FilterProbe.AnswerAsync(socket, buffer.AsMemory(0, 1), stop);
                }
                else
                {
                    await PumpAsync(socket, buffer, send: buffer[0] == Download, stop);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException)
            {
                // The other side ends the test by closing.
            }
        }
    }

    private static async Task<double> MeasureAsync(IPEndPoint server, bool download, CancellationToken stop)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(Length);
        long start = Stopwatch.GetTimestamp();
        long[] bytes = await Task.WhenAll(Enumerable.Range(0, Streams).Select(async _ =>
        {
            using var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(server, stop);
            byte[] buffer = new byte[256 * 1024];
            buffer[0] = download ? Download : (byte)'U';
            await socket.SendAsync(buffer.AsMemory(0, 1), stop);
            return await PumpAsync(socket, buffer, send: !download, limit.Token);
        }));
        stop.ThrowIfCancellationRequested();
        return bytes.Sum() * 8 / Stopwatch.GetElapsedTime(start).TotalSeconds;
    }

    private static async Task<long> PumpAsync(Socket socket, byte[] buffer, bool send, CancellationToken stop)
    {
        long total = 0;
        try
        {
            while (true)
            {
                int count = send ? await socket.SendAsync(buffer, stop) : await socket.ReceiveAsync(buffer, stop);
                if (count == 0)
                {
                    return total;
                }

                total += count;
            }
        }
        catch (OperationCanceledException)
        {
            return total;
        }
    }
}
