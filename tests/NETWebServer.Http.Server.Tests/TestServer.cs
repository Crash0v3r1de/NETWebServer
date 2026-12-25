using System.Net.Sockets;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Http.Rewrite;
using NETWebServer.Logging;
using NETWebServer.Net;

namespace NETWebServer.Http.Server.Tests;

/// <summary>The real server parts in this process, with the given features or else with handlers for tests.</summary>
internal sealed class TestServer : IAsyncDisposable, IListenerEvents
{
    private readonly string _directory = Directory.CreateTempSubdirectory("nws-test-").FullName;
    private readonly LogPump _logs = new();
    private readonly TimerWheel _timers = new(tickMs: 20);
    private readonly MemoryLog _accessLog;
    private readonly HttpConfig _config;
    private readonly MemoryLog _errorLog = new(keep: true);
    private readonly LogChannel _errors;
    private readonly TestFeature _feature = new();

    public TestServer(string serverSettings = "", string httpSettings = "", bool listen = true, bool keepAccessLog = true, IHttpFeature[]? extra = null, bool ssl = false, string listenOptions = "", bool quic = false)
    {
        _accessLog = new MemoryLog(keepAccessLog);
        string path = Path.Combine(_directory, "test.conf");
        File.WriteAllText(path, $$"""
            http {
                log_format test "$request|$status|$body_bytes_sent|$connection_requests|$pipe";
                access_log access.log test;
                keepalive_timeout 5s;
                {{httpSettings}}
                server { listen 127.0.0.1:0{{(ssl ? " ssl default_server" : "")}}{{listenOptions}}; {{(quic ? "listen 127.0.0.1:0 quic;" : "")}} {{System.Text.RegularExpressions.Regex.Replace(serverSettings, @"\bDIR\b", _directory.Replace('\\', '/'))}} location = /hello { return 200 "Hello, World!"; } }
            }
            """);
        IHttpFeature[] features = [new RewriteFeature(), .. extra ?? [_feature]];
        ConfigResult result = new ConfigBinder([.. HttpCoreSettings.Directives, .. features.SelectMany(f => f.Directives)]).Bind(ConfigDocument.Load(path));
        var problems = new List<ConfigProblem>(result.Errors);
        LogChannel access = _logs.Open(_accessLog, LogOverflow.Wait, immediate: true);
        HttpConfig config = _config = HttpConfig.Build(result, features, spec => new AccessLog(spec.Format, access), problems)!;
        Assert.Empty(problems);

        Budget = new MemoryBudget(256 << 20);
        Buffers = new BufferPool(Budget);
        Connections = new ConnectionTable(Budget, 10_000, 0);
        _errors = _logs.Open(_errorLog, LogOverflow.Wait, immediate: true);
        var log = new ErrorLog(_errors, LogLevel.Info);
        Services = new HttpServices(Buffers, Budget, log, _timers);
        config.Activate(Services);
        Endpoint = new Http1Endpoint(config.Listeners[0], new RequestPipeline(log), Services, _timers, "1.0");
        if (listen)
        {
            Listener = new Listener(config.Listeners[0].Address, 100, Connections, Endpoint.Create, this);
            Listener.Start();
        }

        if (quic)
        {
            QuicEndpoint = new Http1Endpoint(config.Listeners.First(l => l.IsQuic), new RequestPipeline(log), Services, _timers, "1.0");
            QuicListener = QuicEndpoint.ListenForHttp3(Connections, this);
            QuicListener.Start();
        }
    }

    /// <summary>A directory that is deleted at the end. Settings can name it as DIR.</summary>
    public string Folder => _directory;

    public MemoryBudget Budget { get; }

    public BufferPool Buffers { get; }

    public HttpServices Services { get; }

    public ConnectionTable Connections { get; }

    public Http1Endpoint Endpoint { get; }

    public Listener? Listener { get; }

    public Http1Endpoint? QuicEndpoint { get; }

    public IServerListener? QuicListener { get; }

    /// <summary>The settings of the listener for HTTP/3.</summary>
    public HttpListenerSettings QuicSettings => _config.Listeners.First(l => l.IsQuic);

    /// <summary>How often the handler for "/slow" has started.</summary>
    public int SlowRequests => _feature.SlowRequests;

    public string AccessLog => _accessLog.Text;

    public string ErrorLog => WrittenLog.Read(_errors, () => _errorLog.Text);

    public async Task<Client> ConnectAsync()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(Listener!.Address);
        return new Client(socket);
    }

    /// <summary>Sends bytes on a new connection and returns everything until the server closes it.</summary>
    public async Task<string> ExchangeAsync(string request)
    {
        using Client client = await ConnectAsync();
        await client.SendAsync(request);
        return await client.ReadToEndAsync();
    }

    public static async Task Eventually(Func<bool> condition, string what)
    {
        for (int i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(25);
        }

        Assert.True(condition(), what);
    }

    /// <summary>Every test ends with the check that nothing leaked and nothing failed inside the server.</summary>
    public async ValueTask DisposeAsync()
    {
        Listener?.Dispose();
        QuicListener?.Dispose();
        await Connections.CloseAllAsync(TimeSpan.FromSeconds(5));
        _timers.Dispose();
        _logs.Dispose();
        _config.Dispose();
        Directory.Delete(_directory, true);
        Assert.Equal(0, Connections.Count);
        Assert.Equal(0, Buffers.Rented);
        Assert.Equal(0, Budget.UsedBy(MemoryUse.Connections));
        Assert.Equal(0, Budget.UsedBy(MemoryUse.Store));
        Assert.Equal(0, Budget.UsedBy(MemoryUse.Cache));
        Assert.DoesNotContain("[crit]", ErrorLog, StringComparison.Ordinal);
    }

    void IListenerEvents.Refused(ClientAddress client, Refusal reason) => Assert.Fail(reason.ToString());

    void IListenerEvents.AcceptFailed(Exception error) => Assert.Fail(error.ToString());

    private sealed class MemoryLog(bool keep) : LogOutput
    {
        private readonly StringBuilder _text = new();

        public override string Name => "memory";

        public string Text
        {
            get
            {
                lock (_text)
                {
                    return _text.ToString();
                }
            }
        }

        public override void Write(ReadOnlySpan<byte> bytes)
        {
            if (!keep)
            {
                return;
            }

            lock (_text)
            {
                _text.Append(Encoding.UTF8.GetString(bytes));
            }
        }
    }
}

/// <summary>Another thread writes the logs, so a test that looks at once could miss an entry.</summary>
internal static class WrittenLog
{
    /// <summary>Returns the text once it has everything that was logged before this call.</summary>
    public static string Read(LogChannel channel, Func<string> text)
    {
        string mark = $"mark-{Guid.NewGuid():N}\n";
        if (channel.Write(Encoding.ASCII.GetBytes(mark)))
        {
            Assert.True(SpinWait.SpinUntil(() => text().Contains(mark, StringComparison.Ordinal), TimeSpan.FromSeconds(10)), "the log is not written");
        }

        return System.Text.RegularExpressions.Regex.Replace(text(), "mark-[0-9a-f]{32}\n", "");
    }
}

internal sealed class Client(Socket socket) : IDisposable
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private readonly byte[] _buffer = new byte[64 * 1024];
    private string _pending = "";

    public Socket Socket => socket;

    public void Dispose() => socket.Dispose();

    public async Task SendAsync(string text)
    {
        ReadOnlyMemory<byte> data = Encoding.Latin1.GetBytes(text);
        while (!data.IsEmpty)
        {
            data = data[await socket.SendAsync(data)..];
        }
    }

    /// <summary>Reads until the connection ends. A reset after some data gives the data and a marker.</summary>
    public async Task<string> ReadToEndAsync()
    {
        var text = new StringBuilder(_pending);
        _pending = "";
        try
        {
            while (await ReceiveAsync() is { Length: > 0 } part)
            {
                text.Append(part);
            }
        }
        catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
        {
            text.Append("<reset>");
        }

        return text.ToString();
    }

    public async Task<string> ReadUntilAsync(string end)
    {
        while (true)
        {
            int found = _pending.IndexOf(end, StringComparison.Ordinal);
            if (found >= 0)
            {
                string result = _pending[..(found + end.Length)];
                _pending = _pending[(found + end.Length)..];
                return result;
            }

            string part = await ReceiveAsync();
            Assert.True(part.Length > 0, $"closed before \"{end}\"; received: {_pending}");
            _pending += part;
        }
    }

    private async Task<string> ReceiveAsync()
    {
        int count = await socket.ReceiveAsync(_buffer.AsMemory()).AsTask().WaitAsync(Patience);
        return Encoding.Latin1.GetString(_buffer, 0, count);
    }
}

/// <summary>Handlers chosen by path, so that tests can reach every way of reading and writing.</summary>
internal sealed class TestFeature : IHttpFeature, IPhaseHandler
{
    private static readonly byte[] Large = [.. Enumerable.Range(0, 3_000_000).Select(i => (byte)('a' + i % 26))];

    private int _slowRequests;

    public int SlowRequests => Volatile.Read(ref _slowRequests);

    public IReadOnlyList<DirectiveSpec> Directives => [];

    public void Inherit(ConfigScope root)
    {
    }

    public void AddHandlers(ConfigScope server, ConfigScope location, HandlerSet handlers) => handlers.Add(Phase.Content, this);

    public async ValueTask<PhaseResult> HandleAsync(HttpExchange exchange)
    {
        string path = Encoding.Latin1.GetString(exchange.Path);
        switch (path)
        {
            case "/echo":
                byte[] body = await ReadAsync(exchange);
                exchange.SetResponse(200, "text/plain"u8.ToArray(), body);
                return PhaseResult.Done;

            case "/count":
                exchange.SetResponse(200, "text/plain"u8.ToArray(), Encoding.ASCII.GetBytes($"{(await ReadAsync(exchange)).Length}"));
                return PhaseResult.Done;

            case "/stream":
                foreach (string part in (string[])["one", "", "two", new string('x', 10_000)])
                {
                    await exchange.WriteAsync(Encoding.ASCII.GetBytes(part));
                }

                return PhaseResult.Done;

            case "/large":
                exchange.SetResponse(200, "text/plain"u8.ToArray(), Large);
                return PhaseResult.Done;

            case "/short":
                exchange.ContentLength = 10;
                await exchange.WriteAsync("only"u8.ToArray());
                return PhaseResult.Done;

            case "/bigheader":
                for (int i = 0; i < 20; i++)
                {
                    exchange.AddHeader("X-Large"u8, new byte[1000].AsSpan().ToArray().Select(_ => (byte)'h').ToArray());
                }

                exchange.SetResponse(200, default, "ok"u8.ToArray());
                return PhaseResult.Done;

            case "/throw":
                throw new HttpFailure(503, "test");

            case "/throw-late":
                await exchange.WriteAsync("partial"u8.ToArray());
                throw new HttpFailure(503, "test");

            case "/slow":
                Interlocked.Increment(ref _slowRequests);
                await Task.Delay(500);
                exchange.SetResponse(200, default, "slow"u8.ToArray());
                return PhaseResult.Done;

            default:
                return PhaseResult.Next;
        }
    }

    private static async Task<byte[]> ReadAsync(HttpExchange exchange)
    {
        var all = new MemoryStream();
        byte[] buffer = new byte[777];
        int count;
        while ((count = await exchange.ReadBodyAsync(buffer)) > 0)
        {
            all.Write(buffer, 0, count);
        }

        return all.ToArray();
    }
}
