using System.Net;
using System.Net.Sockets;

namespace NETWebServer.Net.Tests;

public class WaitTests
{
    /// <summary>
    /// A connection waits without a buffer and takes one only when there is data. If the wait ended
    /// for no reason, an idle connection would hold memory, and no idle timeout would apply to it.
    /// </summary>
    [Fact]
    public async Task Waiting_ends_only_when_there_is_something_to_read()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int early = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, 32), async (_, _) =>
        {
            using var client = new TcpClient { NoDelay = true };
            Task connecting = client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            using var server = new SocketTransport(await listener.AcceptSocketAsync());
            await connecting;
            byte[] data = new byte[100];
            byte[] buffer = new byte[4096];
            Task sending = Task.Run(async () =>
            {
                for (int i = 0; i < 6000; i++)
                {
                    await client.Client.SendAsync(data);
                    if (i % 3 == 0)
                    {
                        await Task.Yield();
                    }
                }

                client.Client.Shutdown(SocketShutdown.Send);
            });
            while (true)
            {
                Assert.True((await server.WaitForDataAsync()).Ok);
                if (!server.IsReadable(out bool _))
                {
                    Interlocked.Increment(ref early);
                }

                if ((await server.ReceiveAsync(buffer)).Bytes == 0)
                {
                    break;
                }
            }

            await sending;
        });
        Assert.Equal(0, early);
    }
}
