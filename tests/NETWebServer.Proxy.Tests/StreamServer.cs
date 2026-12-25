using System.Net;
using System.Net.Sockets;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Http.Server.Tests;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.StreamProxy;

namespace NETWebServer.Proxy.Tests;

/// <summary>A <c>stream</c> block that runs in this process.</summary>
internal sealed class StreamServer : IAsyncDisposable, IListenerEvents
{
    private readonly LogPump _pump = new();
    private readonly TimerWheel _timers = new(tickMs: 20);
    private readonly MemoryBudget _budget = new(256 << 20);
    private readonly TextLog _access = new();
    private readonly TextLog _error = new();
    private readonly LogChannel _errors;
    private readonly StreamConfig _config;
    private readonly List<Listener> _listeners = [];

    public StreamServer(string settings)
    {
        var problems = new List<ConfigProblem>();
        LogChannel access = _pump.Open(_access, LogOverflow.Wait, immediate: true);
        _config = Build("log_format test '$status|$bytes_received|$bytes_sent|$upstream_addr|$ssl_preread_server_name|$ssl_preread_alpn_protocols|$remote_addr'; access_log x.log test;" + settings, problems, access)!;
        Assert.Empty(problems);
        Buffers = new BufferPool(_budget);
        Connections = new ConnectionTable(_budget, 10_000, 0);
        _errors = _pump.Open(_error, LogOverflow.Wait, immediate: true);
        Services = new HttpServices(Buffers, _budget, new ErrorLog(_errors, LogLevel.Info), _timers);
        _config.Activate(Services);
        foreach (StreamListenerSettings settingsOfOne in _config.Listeners)
        {
            var listener = new Listener(settingsOfOne.Address, 100, Connections, new StreamEndpoint(settingsOfOne, Services, Metrics).Create, this);
            listener.Start();
            _listeners.Add(listener);
        }
    }

    public BufferPool Buffers { get; }

    public ConnectionTable Connections { get; }

    public HttpServices Services { get; }

    public StreamMetrics Metrics { get; } = new();

    public string AccessLog => _access.ToString();

    public string ErrorLog => WrittenLog.Read(_errors, _error.ToString);

    public IPEndPoint Address => _listeners[0].Address;

    public static StreamConfig? Build(string settings, List<ConfigProblem> problems, LogChannel? log = null)
    {
        string path = Path.Combine(Path.GetTempPath(), $"nws-{Guid.NewGuid():N}.conf");
        File.WriteAllText(path, $"stream {{ {settings} }}");
        try
        {
            ConfigResult result = new ConfigBinder([.. HttpCoreSettings.Directives, .. new ProxyFeature().Directives, .. StreamConfig.Directives]).Bind(ConfigDocument.Load(path));
            problems.AddRange(result.Errors);
            return result.Ok ? StreamConfig.Build(result, (_, _) => log, problems) : null;
        }
        finally
        {
            File.Delete(path);
        }
    }

    public async Task<Socket> ConnectAsync(int listener = 0)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(_listeners[listener].Address);
        return socket;
    }

    /// <summary>Waits until so many sessions are in the access log, and returns their lines.</summary>
    public async Task<string[]> SessionsAsync(int count)
    {
        for (int i = 0; i < 400 && AccessLog.Count(c => c == '\n') < count; i++)
        {
            await Task.Delay(25);
        }

        string[] lines = AccessLog.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(lines.Length == count, $"{AccessLog}\n{ErrorLog}");
        return lines;
    }

    public async ValueTask DisposeAsync()
    {
        _listeners.ForEach(l => l.Dispose());
        await Connections.CloseAllAsync(TimeSpan.FromSeconds(1));
        _timers.Dispose();
        _config.Dispose();
        _pump.Dispose();
        Assert.Equal(0, Connections.Count);
        Assert.Equal(0, Buffers.Rented);
        Assert.Equal(0, _budget.UsedBy(MemoryUse.Connections));
        Assert.Equal(0, _budget.UsedBy(MemoryUse.Store));
        Assert.DoesNotContain("[crit]", ErrorLog, StringComparison.Ordinal);
    }

    void IListenerEvents.Refused(ClientAddress client, Refusal reason) => Assert.Fail(reason.ToString());

    void IListenerEvents.AcceptFailed(Exception error) => Assert.Fail(error.ToString());

    private sealed class TextLog : LogOutput
    {
        private readonly StringBuilder _text = new();

        public override string Name => "memory";

        public override void Write(ReadOnlySpan<byte> bytes)
        {
            lock (_text)
            {
                _text.Append(Encoding.UTF8.GetString(bytes));
            }
        }

        public override string ToString()
        {
            lock (_text)
            {
                return _text.ToString();
            }
        }
    }
}

/// <summary>A TCP server that greets with its name and then sends everything back in capital letters.</summary>
internal sealed class EchoBackend : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private int _connections;

    /// <param name="name">Sent first, unless it is empty.</param>
    /// <param name="wrap">Puts something around the connection, such as TLS.</param>
    /// <param name="goodbye">Sent after the client has finished.</param>
    public EchoBackend(string name = "", Func<NetworkStream, Task<System.IO.Stream>>? wrap = null, string goodbye = "")
    {
        _listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync();
                Interlocked.Increment(ref _connections);
                _ = ServeAsync(client, name, wrap, goodbye);
            }
        });
    }

    public string Address => _listener.LocalEndpoint.ToString()!;

    public int Connections => Volatile.Read(ref _connections);

    public void Dispose() => _listener.Dispose();

    private static async Task ServeAsync(TcpClient client, string name, Func<NetworkStream, Task<System.IO.Stream>>? wrap, string goodbye)
    {
        using TcpClient owned = client;
        try
        {
            System.IO.Stream stream = wrap is null ? client.GetStream() : await wrap(client.GetStream());
            await stream.WriteAsync(Encoding.ASCII.GetBytes(name));
            byte[] buffer = new byte[16384];
            while (await stream.ReadAsync(buffer) is > 0 and int count)
            {
                await stream.WriteAsync(Encoding.Latin1.GetBytes(Encoding.Latin1.GetString(buffer, 0, count).ToUpperInvariant()));
            }

            await stream.WriteAsync(Encoding.ASCII.GetBytes(goodbye));
        }
        catch (IOException)
        {
            // The proxy has closed the connection.
        }
    }
}
