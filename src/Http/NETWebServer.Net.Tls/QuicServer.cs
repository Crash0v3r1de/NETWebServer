#pragma warning disable CA1416 // The server runs only on Windows and Linux, and asks IsSupported before it uses QUIC.
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace NETWebServer.Net.Tls;

/// <summary>A connection from a client over QUIC, which is always encrypted.</summary>
public sealed class QuicClient : ITlsConnection
{
    internal QuicClient(ClientAddress client, ClientAddress local, string? serverName, TlsServer server)
    {
        Client = client;
        Local = local;
        ServerName = serverName;
        Server = server;
    }

    public QuicConnection Connection { get; private set; } = null!;

    public ClientAddress Client { get; }

    public ClientAddress Local { get; }

    public TlsServer Server { get; }

    public string? ServerName { get; }

    public SslProtocols Protocol => SslProtocols.Tls13;

    public TlsCipherSuite CipherSuite { get; private set; }

    public X509Certificate2? ClientCertificate { get; private set; }

    public bool IsClientVerified => ClientCertificate is not null && ClientProblem is null;

    public string? ClientProblem { get; private set; }

    internal bool CheckClient(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        // .NET compares the name in the certificate with the one of our own server, which means nothing
        // for a client. The result is only remembered. The request is refused later, with an explanation.
        ClientProblem = certificate is null ? null : Server.FindProblem(chain, errors & ~SslPolicyErrors.RemoteCertificateNameMismatch);
        return true;
    }

    internal void Open(QuicConnection connection)
    {
        Connection = connection;
        CipherSuite = connection.NegotiatedCipherSuite;
        if (Server.Verification != ClientVerification.Off)
        {
            ClientCertificate = connection.RemoteCertificate as X509Certificate2;
        }
    }
}

/// <summary>What a protocol over QUIC wants from its connections.</summary>
/// <param name="CloseError">The number that says "no error" when a connection ends.</param>
/// <param name="StreamError">The number for a stream that is given up.</param>
/// <param name="MaxStreams">How many requests a client may have open.</param>
public sealed record QuicSettings(long CloseError, long StreamError, int MaxStreams);

/// <summary>Accepts QUIC connections on one address. The work of QUIC itself is done by MsQuic, which .NET brings or finds.</summary>
public sealed class QuicServer : IServerListener
{
    /// <summary>For requests the client sends 64 KB, and in total 1 MB, before somebody has read it.</summary>
    private const int StreamWindow = 64 * 1024;
    private const int ConnectionWindow = 1024 * 1024;

    /// <summary>Clients of HTTP/3 need three, and some open more to find out if servers accept unknown ones.</summary>
    private const int MaxStreamsInOneDirection = 8;

    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(10);

    /// <summary>A client that does not even confirm that it exists is gone after this time.</summary>
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(60);

    /// <summary>So often it is asked. Without this a long wait for a response would end the connection.</summary>
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(20);

    private readonly ConnectionTable _connections;
    private readonly Func<string?, TlsServer?> _select;
    private readonly Func<QuicSettings> _settings;
    private readonly Func<QuicClient, Connection> _create;
    private readonly Action<Exception?> _onHandshake;
    private readonly IListenerEvents _events;
    private readonly QuicListener _listener;

    // Between the choice of a certificate and the end of the handshake.
    private readonly ConditionalWeakTable<QuicConnection, QuicClient> _opening = [];
    private Task _loop = Task.CompletedTask;
    private readonly bool _refusesIPv4;
    private volatile bool _stopping;

    /// <summary>Opens the address. Throws <see cref="SocketException"/> if it is in use or not allowed.</summary>
    /// <param name="address">Where to listen. Port 0 chooses a free port.</param>
    /// <param name="protocol">The name of the protocol in the handshake.</param>
    /// <param name="backlog">How many connections may be in their handshake or wait to be accepted.</param>
    /// <param name="connections">Limits and tracks connections.</param>
    /// <param name="select">Finds the server for a name in lower case, or for null when the client sent none.</param>
    /// <param name="settings">Asked for each connection.</param>
    /// <param name="create">Creates the connection object for a new client.</param>
    /// <param name="onHandshake">Told about the end of each handshake, with the error if it failed.</param>
    /// <param name="events">Told about refused connections and errors.</param>
    /// <param name="isPortOurs">Whether this program uses the port for QUIC already, with another address.</param>
    public QuicServer(
        IPEndPoint address,
        string protocol,
        int backlog,
        ConnectionTable connections,
        Func<string?, TlsServer?> select,
        Func<QuicSettings> settings,
        Func<QuicClient, Connection> create,
        Action<Exception?> onHandshake,
        IListenerEvents events,
        bool isPortOurs)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (OperatingSystem.IsLinux() && address.Port != 0 && !isPortOurs)
        {
            CheckIsFree(address);
        }

        _connections = connections;
        _select = select;
        _settings = settings;
        _create = create;
        _onHandshake = onHandshake;
        _events = events;
        try
        {
            _listener = QuicListener.ListenAsync(new QuicListenerOptions
            {
                ListenEndPoint = address,
                ListenBacklog = backlog,
                ApplicationProtocols = [new SslApplicationProtocol(protocol)],
                ConnectionOptionsCallback = SelectAsync,
            }).AsTask().GetAwaiter().GetResult();
        }
        catch (QuicException e)
        {
            throw new SocketException((int)SocketError.AddressAlreadyInUse, e.Message);
        }

        Address = _listener.LocalEndPoint;
        _refusesIPv4 = address.Address.Equals(IPAddress.IPv6Any);
    }

    /// <summary>Whether this system can use QUIC. Windows needs TLS 1.3, and Linux the library libmsquic.</summary>
    public static bool IsSupported => QuicListener.IsSupported;

    public IPEndPoint Address { get; }

    public void Start() => _loop = Task.Run(AcceptLoopAsync);

    public void Dispose()
    {
        _stopping = true;
        _listener.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        _loop.Wait(TimeSpan.FromSeconds(5));
    }

    /// <summary>Runs when the first message of a client has arrived. Its address may still be false.</summary>
    private ValueTask<QuicServerConnectionOptions> SelectAsync(QuicConnection connection, SslClientHelloInfo hello, CancellationToken cancellation)
    {
        ClientAddress address = ClientAddress.From(connection.RemoteEndPoint);
        if (_refusesIPv4 && address.IsIPv4)
        {
            // As for TCP, "[::]" is only for IPv6. MsQuic knows no such difference.
            throw new AuthenticationException("the address is only for IPv6");
        }

        Refusal refusal = _connections.Check(address);
        if (refusal != Refusal.None)
        {
            // Before the expensive part. The place itself is reserved only when the address is certain.
            _events.Refused(address, refusal);
            throw new AuthenticationException("there is no room for another connection");
        }

        string? name = TlsServer.NameOf(hello.ServerName);
        TlsServer? server = _select(name);
        if (server?.QuicOptions is not { } options)
        {
            throw new AuthenticationException($"no certificate is configured for \"{name}\"");
        }

        var client = new QuicClient(address, ClientAddress.From(connection.LocalEndPoint), name, server);
        _opening.Add(connection, client);
        if (server.Verification != ClientVerification.Off)
        {
            options = new SslServerAuthenticationOptions
            {
                ServerCertificateContext = options.ServerCertificateContext,
                AllowRenegotiation = false,
                EnabledSslProtocols = options.EnabledSslProtocols,
                ApplicationProtocols = options.ApplicationProtocols,
                ClientCertificateRequired = true,
                CertificateRevocationCheckMode = options.CertificateRevocationCheckMode,
                CertificateChainPolicy = options.CertificateChainPolicy,
                AllowTlsResume = false,
                RemoteCertificateValidationCallback = client.CheckClient,
            };
        }

        QuicSettings settings = _settings();
        return ValueTask.FromResult(new QuicServerConnectionOptions
        {
            ServerAuthenticationOptions = options,
            DefaultCloseErrorCode = settings.CloseError,
            DefaultStreamErrorCode = settings.StreamError,
            MaxInboundBidirectionalStreams = settings.MaxStreams,
            MaxInboundUnidirectionalStreams = MaxStreamsInOneDirection,
            HandshakeTimeout = HandshakeTimeout,
            IdleTimeout = IdleTimeout,
            KeepAliveInterval = KeepAliveInterval,
            InitialReceiveWindowSizes = new QuicReceiveWindowSizes
            {
                Connection = ConnectionWindow,
                RemotelyInitiatedBidirectionalStream = StreamWindow,
                LocallyInitiatedBidirectionalStream = StreamWindow,
                UnidirectionalStream = StreamWindow,
            },
        });
    }

    /// <summary>
    /// MsQuic on Linux shares its ports, so a second copy of the server would quietly take part of the
    /// clients. A plain socket can be opened only if nobody else uses the port.
    /// </summary>
    private static void CheckIsFree(IPEndPoint address)
    {
        // For every address MsQuic uses one socket for both versions of IP.
        bool isAny = address.Address.Equals(IPAddress.Any) || address.Address.Equals(IPAddress.IPv6Any);
        bool isDual = isAny && Socket.OSSupportsIPv6;
        using var socket = new Socket(isDual ? AddressFamily.InterNetworkV6 : address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        if (isDual)
        {
            socket.DualMode = true;
        }

        socket.Bind(isDual ? new IPEndPoint(IPAddress.IPv6Any, address.Port) : address);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stopping)
        {
            QuicConnection connection;
            try
            {
                connection = await _listener.AcceptConnectionAsync().ConfigureAwait(false);
            }
            catch (Exception) when (_stopping)
            {
                return;
            }
            catch (Exception e) when (e is AuthenticationException or QuicException { QuicError: not QuicError.OperationAborted } or OperationCanceledException)
            {
                // The handshake of one client has failed.
                _onHandshake(e);
                continue;
            }
            catch (Exception e)
            {
                _events.AcceptFailed(e);
                await Task.Delay(100).ConfigureAwait(false);
                continue;
            }

            Accept(connection);
        }
    }

    private void Accept(QuicConnection connection)
    {
        try
        {
            if (!_opening.TryGetValue(connection, out QuicClient? client))
            {
                throw new InvalidOperationException("A connection came without a choice of its certificate.");
            }

            _ = _opening.Remove(connection);
            Refusal refusal = _connections.TryReserve(client.Client);
            if (refusal != Refusal.None)
            {
                _ = CloseAsync(connection);
                _events.Refused(client.Client, refusal);
                return;
            }

            Connection made;
            try
            {
                client.Open(connection);
                made = _create(client);
            }
            catch
            {
                _connections.Release(client.Client);
                throw;
            }

            _onHandshake(null);
            _connections.Start(made, client.Client);
        }
        catch (Exception e)
        {
            // One bad connection must never end the accept loop.
            _ = CloseAsync(connection);
            _events.AcceptFailed(e);
        }
    }

    private static async Task CloseAsync(QuicConnection connection)
    {
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception e) when (e is QuicException or ObjectDisposedException)
        {
            // It has ended by itself.
        }
    }
}
