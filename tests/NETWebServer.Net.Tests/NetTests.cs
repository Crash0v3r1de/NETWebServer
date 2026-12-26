using System.Net;
using System.Net.Sockets;
using NETWebServer.Core;
using NETWebServer.Platform;

namespace NETWebServer.Net.Tests;

public sealed class NetTests : IListenerEvents, IDisposable
{
    private readonly List<Refusal> _refusals = [];
    private readonly List<Listener> _listeners = [];

    public void Dispose() => _listeners.ForEach(l => l.Dispose());

    void IListenerEvents.Refused(ClientAddress client, Refusal reason)
    {
        lock (_refusals)
        {
            _refusals.Add(reason);
        }
    }

    void IListenerEvents.AcceptFailed(Exception error) => Assert.Fail(error.ToString());

    private Listener Listen(ConnectionTable table, IPEndPoint? address = null)
    {
        var listener = new Listener(address ?? new IPEndPoint(IPAddress.Loopback, 0), 511, table, t => new Waiting(t), this);
        _listeners.Add(listener);
        listener.Start();
        return listener;
    }

    [Fact]
    public void QueuesAsManyClientsAsConfigured()
    {
        // Nothing accepts them. Linux has its own limit, usually 4,096.
        using var listener = new Listener(new IPEndPoint(IPAddress.Loopback, 0), 511, new ConnectionTable(new MemoryBudget(1 << 20), 1000, 0), t => new Waiting(t), this);
        var clients = new List<Socket>();
        try
        {
            for (int i = 0; i < 400; i++)
            {
                clients.Add(Connect(listener));
            }
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public void PromptWorkRunsOnce()
    {
        var seen = new int[1000];
        using var done = new CountdownEvent(seen.Length);
        for (int i = 0; i < seen.Length; i++)
        {
            int index = i;
            PromptWork.Queue(() =>
            {
                Interlocked.Increment(ref seen[index]);
                done.Signal();
            });
        }

        Assert.True(done.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        Assert.All(seen, count => Assert.Equal(1, count));
    }

    [Fact]
    public async Task PromptWorkCanBeAwaitedAgain()
    {
        var turn = new PromptWork();
        int thread = 0;
        for (int i = 0; i < 1000; i++)
        {
            await turn;
            thread = Environment.CurrentManagedThreadId;
        }

        Assert.NotEqual(0, thread);
    }

    private static Socket Connect(Listener listener)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ReceiveTimeout = 5000 };
        try
        {
            socket.Connect(listener.Address);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset)
        {
            // The server refused so fast that the system tells it already here. IsClosed is true then.
        }

        return socket;
    }

    /// <summary>True when the server closed or reset the connection.</summary>
    private static bool IsClosed(Socket socket)
    {
        try
        {
            return socket.Receive(new byte[1]) == 0;
        }
        catch (SocketException e)
        {
            return e.SocketErrorCode != SocketError.TimedOut;
        }
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(50);
        }

        Assert.True(condition());
    }

    [Theory]
    [InlineData("192.0.2.7", "192.0.2.7", true)]
    [InlineData("::ffff:192.0.2.7", "192.0.2.7", true)]
    [InlineData("2001:db8::1", "2001:db8::1", false)]
    public void Addresses_round_trip(string text, string expected, bool v4)
    {
        ClientAddress address = ClientAddress.From(new IPEndPoint(IPAddress.Parse(text), 1234));
        Assert.Equal(v4, address.IsIPv4);
        Assert.Equal(IPAddress.Parse(expected), address.ToIPAddress());
        var writer = new ByteWriter(new byte[64]);
        address.AppendAddress(ref writer);
        Assert.Equal(expected, System.Text.Encoding.ASCII.GetString(writer.Written));
    }

    [Fact]
    public void One_ipv6_network_counts_as_one_client()
    {
        static ClientAddress Of(string ip) => ClientAddress.From(new IPEndPoint(IPAddress.Parse(ip), 1));
        Assert.Equal(Of("2001:db8:1:2::1").LimitKey, Of("2001:db8:1:2:ffff::9").LimitKey);
        Assert.NotEqual(Of("2001:db8:1:2::1").LimitKey, Of("2001:db8:1:3::1").LimitKey);
    }

    [Fact]
    public async Task Limits_connections_per_client_and_in_total()
    {
        var budget = new MemoryBudget(64 << 20);
        var table = new ConnectionTable(budget, maxTotal: 3, maxPerClient: 2);
        Listener listener = Listen(table);
        using Socket first = Connect(listener);
        await Eventually(() => table.Count == 1);
        using Socket second = Connect(listener);
        await Eventually(() => table.Count == 2);
        using Socket third = Connect(listener);
        Assert.True(IsClosed(third));
        await Eventually(() => _refusals is [Refusal.ClientLimit]);

        first.Dispose();
        await Eventually(() => table.Count == 1);
        using Socket fourth = Connect(listener);
        await Eventually(() => table.Count == 2);
        await table.CloseAllAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, table.Count);
        Assert.Equal(0, budget.Used);

        var total = new ConnectionTable(budget, maxTotal: 1, maxPerClient: 0);
        Listener other = Listen(total);
        using Socket a = Connect(other);
        await Eventually(() => total.Count == 1);
        using Socket b = Connect(other);
        Assert.True(IsClosed(b));
        await Eventually(() => _refusals[^1] == Refusal.TotalLimit);
    }

    [Fact]
    public async Task Refuses_connections_when_memory_is_nearly_used_up()
    {
        var budget = new MemoryBudget(1 << 20);
        budget.TryCharge(MemoryUse.Store, 1000 << 10);
        Listener listener = Listen(new ConnectionTable(budget, 100, 0));
        using Socket socket = Connect(listener);
        Assert.True(IsClosed(socket));
        await Eventually(() => _refusals is [Refusal.Memory]);
    }

    [Fact]
    public void A_port_in_use_is_an_error()
    {
        var table = new ConnectionTable(new MemoryBudget(1 << 20), 10, 0);
        Listener first = Listen(table);
        Assert.Throws<SocketException>(() => Listen(table, first.Address));
    }

    [Fact]
    public async Task Many_connections_open_and_close_without_leaks()
    {
        var budget = new MemoryBudget(256 << 20);
        var table = new ConnectionTable(budget, 10_000, 1000);
        Listener listener = Listen(table);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 100; i++)
            {
                Connect(listener).Dispose();
            }
        })));
        await Eventually(() => table.Count == 0);
        Assert.Equal(0, budget.Used);
        Assert.Empty(_refusals);
    }

    private sealed class Waiting(Transport transport) : Connection
    {
        public override void CloseWhenIdle() => transport.Close();

        public override bool CloseIfIdle()
        {
            transport.Close();
            return true;
        }

        public override void Abort() => transport.Abort();

        protected override async Task RunAsync()
        {
            await transport.WaitForDataAsync();
            transport.Dispose();
        }
    }
}
