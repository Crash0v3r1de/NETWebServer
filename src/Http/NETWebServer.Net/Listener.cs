using System.Net;
using System.Net.Sockets;

namespace NETWebServer.Net;

/// <summary>What happens on a listener that the server may want to log.</summary>
public interface IListenerEvents
{
    void Refused(ClientAddress client, Refusal reason);

    void AcceptFailed(Exception error);
}

/// <summary>An open address of the server.</summary>
public interface IServerListener : IDisposable
{
    /// <summary>The address in use, with the port that was chosen for port 0.</summary>
    IPEndPoint Address { get; }

    /// <summary>Starts to accept connections. Disposing stops that, and leaves open connections alone.</summary>
    void Start();
}

/// <summary>Accepts TCP connections on one address.</summary>
public sealed class Listener : IServerListener
{
    private const int SolSocket = 1;
    private const int SoReusePort = 15;
    private const int IpProtoTcp = 6;
    private const int TcpNotSentLowat = 25;

    private readonly ConnectionTable _connections;
    private readonly Func<Transport, Connection> _create;
    private readonly IListenerEvents _events;
    private readonly Socket[] _sockets;
    private readonly List<Task> _loops = [];
    private volatile bool _stopping;
    private bool _acceptsWaiting;

    /// <summary>Opens the address. Throws <see cref="SocketException"/> if it is in use or not allowed.</summary>
    /// <param name="address">Where to listen. Port 0 chooses a free port.</param>
    /// <param name="backlog">How many connections may wait to be accepted.</param>
    /// <param name="connections">Limits and tracks connections.</param>
    /// <param name="create">Creates the connection object for a new client.</param>
    /// <param name="events">Told about refused connections and errors.</param>
    public Listener(IPEndPoint address, int backlog, ConnectionTable connections, Func<Transport, Connection> create, IListenerEvents events)
    {
        ArgumentNullException.ThrowIfNull(address);
        _connections = connections;
        _create = create;
        _events = events;

        // Linux can spread new connections over several sockets. Windows does it with one socket.
        int sockets = OperatingSystem.IsLinux() ? Math.Clamp(Environment.ProcessorCount / 2, 1, 4) : 1;
        var opened = new List<Socket>();
        try
        {
            Socket first = Open(address, reusePort: false);
            Address = (IPEndPoint)first.LocalEndPoint!;
            if (sockets == 1)
            {
                opened.Add(first);
            }
            else
            {
                // The plain bind above proved that no other program uses the port. With SO_REUSEPORT
                // alone, a second copy of the server would quietly take part of the traffic.
                first.Dispose();
                for (int i = 0; i < sockets; i++)
                {
                    opened.Add(Open(Address, reusePort: true));
                }
            }

            opened.ForEach(s => s.Listen(QueueLength(backlog)));
        }
        catch
        {
            opened.ForEach(s => s.Dispose());
            throw;
        }

        _sockets = [.. opened];
    }

    public IPEndPoint Address { get; }

    public void Start()
    {
        int loopsPerSocket = _sockets.Length > 1 ? 1 : Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
        foreach (Socket socket in _sockets)
        {
            for (int i = 0; i < loopsPerSocket; i++)
            {
                // On the pool: while clients keep arriving, the loop does not return to its caller.
                _loops.Add(Task.Run(() => AcceptLoopAsync(socket)));
            }
        }
    }

    /// <summary>Stops accepting. Open connections are not affected.</summary>
    public void Dispose()
    {
        _stopping = true;
        foreach (Socket socket in _sockets)
        {
            socket.Dispose();
        }

        Task.WaitAll([.. _loops], TimeSpan.FromSeconds(5));
    }

    // Windows cuts the queue to 200 and refuses clients beyond that. Only a negative number, called
    // SOMAXCONN_HINT there, gets a longer one, up to 65,535.
    private static int QueueLength(int backlog) =>
        OperatingSystem.IsWindows() && backlog > 200 ? -Math.Min(backlog, ushort.MaxValue) : backlog;

    private static Socket Open(IPEndPoint address, bool reusePort)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Without this, another program could bind the same port and take connections.
                socket.ExclusiveAddressUse = true;

                // A client can give up between the question whether one waits and the accept.
                socket.Blocking = false;
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                // As in nginx, [::]:80 is IPv6 only. IPv4 needs its own listen directive.
                socket.DualMode = false;
            }

            if (reusePort)
            {
                socket.SetRawSocketOption(SolSocket, SoReusePort, [1, 0, 0, 0]);
            }

            if (OperatingSystem.IsLinux())
            {
                // Accepted connections inherit this. Linux may otherwise queue megabytes for one client
                // and report progress only after a third of that is gone, so a slow but steady reader
                // would look stuck and reach send_timeout. It also saves kernel memory. 128 KB.
                socket.SetRawSocketOption(IpProtoTcp, TcpNotSentLowat, [0, 0, 2, 0]);
            }

            socket.Bind(address);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task AcceptLoopAsync(Socket listener)
    {
        while (!_stopping)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync().ConfigureAwait(false);
            }
            catch (Exception) when (_stopping)
            {
                return;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
                // The client gave up while waiting in the queue.
                continue;
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                // Usually no file descriptors are left. Trying again at once would only use up the CPU.
                _events.AcceptFailed(e);
                await Task.Delay(100).ConfigureAwait(false);
                continue;
            }

            Accept(client);

            // On Windows the next asynchronous accept ends only after a turn in the queue of the thread
            // pool, even if clients are waiting. On a busy server that is one client every 50 ms.
            // One loop at a time does this. Several would reach for the same client.
            if (OperatingSystem.IsWindows() && !Interlocked.Exchange(ref _acceptsWaiting, true))
            {
                while (!_stopping && AcceptWaiting(listener) is { } next)
                {
                    Accept(next);
                }

                Volatile.Write(ref _acceptsWaiting, false);
            }
        }
    }

    /// <summary>Accepts a client that is already waiting, or returns null.</summary>
    private static Socket? AcceptWaiting(Socket listener)
    {
        try
        {
            return listener.Poll(0, SelectMode.SelectRead) ? listener.Accept() : null;
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // The client gave up, or something that the next asynchronous accept reports.
            return null;
        }
    }

    private void Accept(Socket socket)
    {
        SocketTransport? transport = null;
        try
        {
            transport = new SocketTransport(socket);
            Refusal refusal = _connections.TryReserve(transport.Client);
            if (refusal != Refusal.None)
            {
                transport.Abort();
                transport.Dispose();
                _events.Refused(transport.Client, refusal);
                return;
            }

            Connection connection;
            try
            {
                connection = _create(transport);
            }
            catch
            {
                _connections.Release(transport.Client);
                throw;
            }

            _connections.Start(connection, transport.Client);
        }
        catch (Exception e)
        {
            // One bad connection must never end the accept loop.
            transport?.Dispose();
            socket.Dispose();
            _events.AcceptFailed(e);
        }
    }
}
