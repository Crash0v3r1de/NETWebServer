using System.Runtime.CompilerServices;
using System.Text;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Logging;
using NETWebServer.Net;
using NETWebServer.Net.Tls;
using NETWebServer.Protocols.Preface;
using NETWebServer.Proxy;
using NETWebServer.Upstream;

namespace NETWebServer.StreamProxy;

/// <summary>One client connection of a <c>stream</c> server, and the connection to the server behind it.</summary>
internal sealed class StreamSession : Connection, ITimeoutHandler
{
    private const int Ok = 200;
    private const int BadData = 400;
    private const int Forbidden = 403;
    private const int Failed = 500;
    private const int BadServer = 502;
    private const int Busy = 503;

    private readonly StreamEndpoint _endpoint;
    private readonly TimerNode _timer;
    private readonly Choice _choice = new();
    private readonly List<(StreamZone Zone, UInt128 Key)> _counted = [];
    private readonly long _started = PreciseTime.Milliseconds;

    // Protects the transports against being closed from outside while they are exchanged or freed.
    private readonly Lock _lock = new();
    private StreamListenerSettings? _settings;
    private Transport _transport;
    private Relay? _relay;
    private bool _aborted;
    private bool _late;
    private byte[] _name = [];
    private byte[] _protocols = [];

    public StreamSession(StreamEndpoint endpoint, Transport transport)
    {
        _endpoint = endpoint;
        _transport = transport;
        _timer = new TimerNode(this);
        Peer = transport.Client;
        Client = transport.Client;
        Local = transport.Local;
    }

    /// <summary>The configuration must stay as long as the session, which may be hours.</summary>
    public override object? SettingsInUse => Volatile.Read(ref _settings);

    // --- For variables ---

    /// <summary>The client, or whom a load balancer named as the client.</summary>
    public ClientAddress Client { get; private set; }

    /// <summary>The other end of the connection.</summary>
    public ClientAddress Peer { get; }

    public ClientAddress Local { get; private set; }

    /// <summary>How it ended, in the numbers that nginx uses.</summary>
    public int Status { get; private set; }

    public TlsTransport? Tls { get; private set; }

    public ReadOnlySpan<byte> PrereadName => _name;

    /// <summary>With commas between them.</summary>
    public ReadOnlySpan<byte> PrereadProtocols => _protocols;

    public int PrereadVersion { get; private set; }

    public IReadOnlyList<Peer> Tried => _choice.Tried;

    public long ElapsedMs => PreciseTime.Milliseconds - _started;

    public long ConnectMs { get; private set; } = -1;

    public long FirstByteMs => _relay is { FirstByteAt: > 0 } relay ? relay.FirstByteAt - relay.StartedAt + ConnectMs : -1;

    public long ServerMs => _relay is { } relay ? relay.EndedAt - relay.StartedAt + ConnectMs : -1;

    public long Received => _relay?.FromClient.Received ?? 0;

    public long Sent => _relay?.FromServer.Sent ?? 0;

    public long ServerSent => _relay?.FromClient.Sent ?? 0;

    public long ServerReceived => _relay?.FromServer.Received ?? 0;

    private ErrorLog Log => _endpoint.Services.Log;

    // --- Ending from outside ---

    /// <summary>A session has no moment between two requests, so it goes on until it ends or until the server aborts it.</summary>
    public override void CloseWhenIdle()
    {
    }

    public override bool CloseIfIdle() => false;

    public override void Abort()
    {
        lock (_lock)
        {
            _aborted = true;
            _relay?.Abort();
            _transport.Abort();
        }
    }

    void ITimeoutHandler.OnTimeout()
    {
        _late = true;
        Abort();
    }

    // --- The session ---

    protected override async Task RunAsync()
    {
        _endpoint.Metrics.Begin();
        try
        {
            StreamListenerSettings settings = UseCurrentSettings();
            Status = await ServeAsync(settings.Route).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Status = Failed;
            Log.Write(LogLevel.Critical, LogEvent.UnhandledError, $"a TCP session of {Client} failed because of an error in the server", e);
        }

        try
        {
            _endpoint.Services.Timers.Remove(_timer);
            foreach ((StreamZone zone, UInt128 key) in _counted)
            {
                zone.Zone.Leave(key);
            }

            _endpoint.Metrics.End(this);
            foreach (StreamLog log in _settings!.Route.Logs)
            {
                log.Write(this);
            }
        }
        catch (Exception e)
        {
            Log.Write(LogLevel.Critical, LogEvent.UnhandledError, "the end of a TCP session failed because of an error in the server", e);
        }
        finally
        {
            lock (_lock)
            {
                _transport.Dispose();
            }

            Volatile.Write(ref _settings, null);
        }
    }

    private StreamListenerSettings UseCurrentSettings()
    {
        // After this either the reload sees that the settings are in use, or this sees the new ones.
        StreamListenerSettings settings;
        do
        {
            settings = _endpoint.Current;
            Interlocked.Exchange(ref _settings, settings);
        }
        while (!ReferenceEquals(settings, _endpoint.Current));
        return settings;
    }

    private async ValueTask<int> ServeAsync(StreamRoute route)
    {
        if (route.LoadBalancers is { } trusted && !await ReadPrefaceAsync(route, trusted).ConfigureAwait(false))
        {
            return BadData;
        }

        if (route.Rules.Check(Client) == false)
        {
            Write(LogLevel.Error, LogEvent.RequestRejected, "access is forbidden by a rule");
            return Forbidden;
        }

        if (TryCount(route) is { } refused)
        {
            return refused;
        }

        bool isReady = route.Tls is { } tls ? await OpenTlsAsync(route, tls).ConfigureAwait(false)
            : !route.Settings.Preread!.Value || await PrereadAsync(route).ConfigureAwait(false);
        return isReady ? await ProxyAsync(route).ConfigureAwait(false) : BadData;
    }

    /// <summary>Counts the session for every <c>limit_conn</c>. Returns a status if there are too many.</summary>
    private int? TryCount(StreamRoute route)
    {
        foreach (StreamLimit limit in route.Settings.Limits)
        {
            if (limit.Zone.KeyOf(this) is not { } value)
            {
                Write(LogLevel.Error, LogEvent.RequestRejected, $"the key for zone \"{limit.Zone.Name}\" is too long");
                return BadData;
            }

            if (value.Length == 0)
            {
                continue;
            }

            UInt128 key = limit.Zone.Zone.KeyFor(value);
            if (!limit.Zone.Zone.TryEnter(key, limit.Max))
            {
                Write(LogLevel.Error, LogEvent.RequestLimited, $"there are too many connections for zone \"{limit.Zone.Name}\"");
                return Busy;
            }

            _counted.Add((limit.Zone, key));
        }

        return null;
    }

    // --- What comes before the data ---

    /// <summary>Reads the header that a load balancer sends first.</summary>
    private async ValueTask<bool> ReadPrefaceAsync(StreamRoute route, IReadOnlyList<AddressRange> trusted)
    {
        if (!RealIpSettings.Contains(trusted, Peer))
        {
            Write(LogLevel.Info, LogEvent.RequestRejected, "it is not a load balancer named by \"set_real_ip_from\", and only those may connect here");
            return false;
        }

        ProxyEnd source = default;
        ProxyEnd destination = default;
        ProxyHeaderStatus status = ProxyHeaderStatus.NeedMore;
        bool isRead = await ReadFirstAsync(BufferSize.Small, route.Settings.PrefaceTimeout!.Value, data =>
        {
            status = ProxyHeader.Parse(data, out int consumed, out source, out destination);
            return status switch { ProxyHeaderStatus.NeedMore => null, ProxyHeaderStatus.Error => -1, _ => consumed };
        }).ConfigureAwait(false);
        if (!isRead)
        {
            Write(LogLevel.Info, LogEvent.RequestRejected, "the load balancer did not send a valid header of the PROXY protocol");
            return false;
        }

        if (status == ProxyHeaderStatus.Done)
        {
            Client = ClientAddress.From(source.Address, source.Port);
            Local = ClientAddress.From(destination.Address, destination.Port);
        }

        return true;
    }

    /// <summary>Reads the name in a TLS handshake, which stays between the client and the server behind.</summary>
    private async ValueTask<bool> PrereadAsync(StreamRoute route)
    {
        bool isRead = await ReadFirstAsync(BufferSize.Medium, route.Settings.PrereadTimeout!.Value, data =>
        {
            switch (ClientHello.Parse(data, out ClientHello hello))
            {
                case ClientHelloStatus.NeedMore:
                    return null;
                case ClientHelloStatus.Error:
                    return -1;
                case ClientHelloStatus.Done:
                    // Host names have no case, and a "map" or "hash" should not see two where there is one.
                    _name = hello.ServerName.ToArray();
                    Ascii.ToLowerInPlace(_name, out _);
                    _protocols = Join(hello.Protocols);
                    PrereadVersion = hello.Version;
                    return 0;
                default:
                    // Not TLS. The variables stay empty, so that a "map" can send it somewhere else.
                    return 0;
            }
        }).ConfigureAwait(false);
        if (!isRead)
        {
            Write(LogLevel.Info, LogEvent.HandshakeFailed, _late ? "it did not send the first message of a TLS handshake in time" : "it did not send a valid first message of a TLS handshake");
        }

        return isRead;
    }

    private static byte[] Join(ReadOnlySpan<byte> protocols)
    {
        if (protocols.IsEmpty)
        {
            return [];
        }

        // Each length byte but the first becomes a comma.
        byte[] joined = protocols[1..].ToArray();
        for (int i = protocols[0]; i < joined.Length; i += protocols[i + 1] + 1)
        {
            joined[i] = (byte)',';
        }

        return joined;
    }

    /// <summary>
    /// Collects the first bytes until <paramref name="parse"/> is content. Those that it does not
    /// use come again for whoever reads next.
    /// </summary>
    /// <param name="size">The most that is collected.</param>
    /// <param name="timeout">For all of it.</param>
    /// <param name="parse">Returns how many bytes it has used, null if it needs more, or -1 if they are wrong.</param>
    private async ValueTask<bool> ReadFirstAsync(BufferSize size, TimeSpan timeout, Func<ReadOnlySpan<byte>, int?> parse)
    {
        TimerWheel timers = _endpoint.Services.Timers;
        timers.Schedule(_timer, (long)timeout.TotalMilliseconds);
        BufferLease buffer = default;
        try
        {
            int length = 0;
            while (true)
            {
                if (buffer.IsEmpty && (await _transport.WaitForDataAsync().ConfigureAwait(false) is { Ok: false } || !_endpoint.Services.Buffers.TryRent(size, out buffer)))
                {
                    return false;
                }

                if (length == buffer.Memory.Length)
                {
                    return false;
                }

                IoResult received = await _transport.ReceiveAsync(buffer.Memory[length..]).ConfigureAwait(false);
                if (!received.Ok || received.Bytes == 0)
                {
                    return false;
                }

                length += received.Bytes;
                switch (parse(buffer.Span[..length]))
                {
                    case null:
                        continue;
                    case < 0:
                        return false;
                    case int used:
                        if (!TimerWheel.Cancel(_timer))
                        {
                            return false;
                        }

                        if (used < length)
                        {
                            Replace(new PrefacedTransport(_transport, buffer.Span[used..length].ToArray()));
                        }

                        return true;
                }
            }
        }
        finally
        {
            TimerWheel.Cancel(_timer);
            if (!buffer.IsEmpty)
            {
                buffer.Return();
            }
        }
    }

    private async ValueTask<bool> OpenTlsAsync(StreamRoute route, TlsServer server)
    {
        var tls = new TlsTransport(_transport, new TlsEndpoint(_ => server, _endpoint.Services.Handshakes, _endpoint.Services.Budget));
        Replace(tls);
        _endpoint.Services.Timers.Schedule(_timer, (long)route.Settings.HandshakeTimeout!.Value.TotalMilliseconds);
        OpenResult opened = await tls.OpenAsync().ConfigureAwait(false);
        bool isInTime = TimerWheel.Cancel(_timer);
        if (!opened.Ok || !isInTime)
        {
            if (!isInTime || opened.Problem is not null)
            {
                Write(LogLevel.Info, LogEvent.HandshakeFailed, $"the TLS handshake failed: {(isInTime ? opened.Problem : "it took too long")}");
            }

            return false;
        }

        Tls = tls;
        bool isRefused = server.Verification switch
        {
            ClientVerification.On => !tls.IsClientVerified,
            ClientVerification.Optional => tls.ClientProblem is not null,
            _ => false,
        };
        if (isRefused)
        {
            Write(LogLevel.Info, LogEvent.RequestRejected, tls.ClientProblem is null ? "it sent no certificate" : $"its certificate is not valid: {tls.ClientProblem}");
        }

        return !isRefused;
    }

    private void Replace(Transport transport)
    {
        lock (_lock)
        {
            _transport = transport;
        }
    }

    // --- The server behind ---

    private async ValueTask<int> ProxyAsync(StreamRoute route)
    {
        StreamSettings settings = route.Settings;
        string host = route.TargetHost;
        if ((route.Servers ?? FindServers(route, out host)) is not { } use)
        {
            return BadServer;
        }

        string tlsName = host;
        if (route.HashKeys.TryGetValue(use.Settings, out StreamTemplate? key))
        {
            if (key.Evaluate(this) is not { } value)
            {
                Write(LogLevel.Error, LogEvent.RequestRejected, "the key for \"hash\" is too long");
                return BadData;
            }

            _choice.Key = value;
        }

        if (route.ServerTls is not null && settings.ServerTlsName is { } template)
        {
            tlsName = template.Evaluate(this) is { } name ? Encoding.UTF8.GetString(name) : "";
        }

        byte[] preface = settings.SendPreface!.Value ? Preface() : [];
        long started = PreciseTime.Milliseconds;
        while (true)
        {
            Peer? peer = await use.Group.SelectAsync(_choice).ConfigureAwait(false);
            if (peer is null)
            {
                Write(LogLevel.Error, LogEvent.UpstreamFailed, $"no server of \"{use.Settings.Name}\" can take the connection");
                return BadServer;
            }

            long connecting = PreciseTime.Milliseconds;
            ConnectResult result = await peer.ConnectAsync(
                route.ServerTls, tlsName, (long)settings.ConnectTimeout!.Value.TotalMilliseconds, preface: preface).ConfigureAwait(false);
            if (result.Connection is { } connection)
            {
                ConnectMs = PreciseTime.Milliseconds - connecting;
                try
                {
                    return await RelayAsync(settings, connection).ConfigureAwait(false);
                }
                finally
                {
                    lock (_lock)
                    {
                        connection.Dispose();
                    }

                    use.Group.Release(_choice, peer, new Outcome(IsFailure: false, IsError: false));
                }
            }

            bool isServersFault = result.Problem.IsServersFault();
            use.Group.Release(_choice, peer, new Outcome(isServersFault, isServersFault ? true : null));
            Write(LogLevel.Error, LogEvent.UpstreamFailed, $"cannot use server {Encoding.UTF8.GetString(peer.Name.Span)}: {result.Reason}");
            long triesMs = (long)settings.TriesTimeout!.Value.TotalMilliseconds;
            if (result.Problem == UpstreamProblem.NoMemory || _aborted || !settings.TryNext!.Value || !use.Group.HasOther(_choice)
                || (settings.MaxTries > 0 && _choice.Tried.Count >= settings.MaxTries)
                || (triesMs > 0 && PreciseTime.Milliseconds - started >= triesMs))
            {
                return BadServer;
            }
        }
    }

    /// <summary>Finds the servers for an address that comes from variables.</summary>
    private GroupUse? FindServers(StreamRoute route, out string host)
    {
        host = "";
        string? text = route.Settings.DynamicTarget!.Evaluate(this) is { Length: > 0 } value ? Encoding.UTF8.GetString(value) : null;
        ProxyTarget? target = text is null ? null : ProxyTarget.ParseServer(text, isSecure: false);
        if (target is null or { SocketPath: not null } || (target.Port < 0 && route.Upstreams.FindBlock(target.Host) is null))
        {
            Write(LogLevel.Error, LogEvent.UpstreamFailed, text is null
                ? "the address in \"proxy_pass\" is empty or too long"
                : $"\"{text}\" is neither the name of an upstream nor an address with a port");
            return null;
        }

        host = target.Host;
        GroupUse? use = route.Upstreams.FindDynamic(target.Host, target.Port, target.DefaultPort, route.Resolver);
        if (use is null)
        {
            Write(LogLevel.Error, LogEvent.UpstreamFailed, "there are too many different servers from variables");
        }

        return use;
    }

    /// <summary>The header of the PROXY protocol, version 1, that tells the server who the client is.</summary>
    private byte[] Preface()
    {
        Span<byte> buffer = stackalloc byte[128];
        var writer = new ByteWriter(buffer);
        writer.Append(Client.IsIPv4 && Local.IsIPv4 ? "PROXY TCP4 "u8 : "PROXY TCP6 "u8);
        Append(Client, Client.IsIPv4 && !Local.IsIPv4, ref writer);
        Append(Local, Local.IsIPv4 && !Client.IsIPv4, ref writer);
        writer.Append(Client.Port);
        writer.Append((byte)' ');
        writer.Append(Local.Port);
        writer.Append("\r\n"u8);
        return writer.Written.ToArray();

        static void Append(ClientAddress address, bool asIPv6, ref ByteWriter writer)
        {
            writer.Append(asIPv6 ? "::ffff:"u8 : default);
            address.AppendAddress(ref writer);
            writer.Append((byte)' ');
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<int> RelayAsync(StreamSettings settings, UpstreamConnection connection)
    {
        var relay = new Relay(_transport, connection.BeginTunnel(), _endpoint.Services, (long)settings.IdleTimeout!.Value.TotalMilliseconds, settings.HalfClose!.Value);
        lock (_lock)
        {
            _relay = relay;
            if (_aborted)
            {
                return Failed;
            }
        }

        await relay.RunAsync().ConfigureAwait(false);
        if (relay.IsOutOfMemory)
        {
            Write(LogLevel.Error, LogEvent.ConnectionRefusedMemory, "the memory budget is used up");
        }

        return relay.IsOutOfMemory ? Failed : Ok;
    }

    private void Write(LogLevel level, LogEvent id, string problem)
    {
        if (Log.IsEnabled(level))
        {
            Log.Write(level, id, $"client {Client} of TCP port {Local.Port}: {problem}");
        }
    }
}
