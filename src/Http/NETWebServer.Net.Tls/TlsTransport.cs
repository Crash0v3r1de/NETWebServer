using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NETWebServer.Core;

namespace NETWebServer.Net.Tls;

/// <summary>What the TLS connections of one listener share.</summary>
/// <param name="select">Finds the server for a name in lower case, or for null when the client sent none.</param>
/// <param name="gate">Limits handshakes. Usually one for the whole server.</param>
/// <param name="budget">Charged for every connection.</param>
public sealed class TlsEndpoint(Func<string?, TlsServer?> select, HandshakeGate gate, MemoryBudget budget)
{
    internal HandshakeGate Gate => gate;

    internal MemoryBudget Budget => budget;

    internal TlsServer? Select(string? name) => select(name);
}

/// <summary>An encrypted connection on top of another transport.</summary>
public sealed class TlsTransport : Transport
{
    /// <summary>Measured idle cost on top of the plain connection, rounded up. Most of it is native memory.</summary>
    public static readonly int BytesPerConnection = OperatingSystem.IsWindows() ? 12 * 1024 : 28 * 1024;

    /// <summary>The most data in one TLS record. SslStream sends each record on its own anyway.</summary>
    private const int MaxRecordBytes = 16 * 1024;

    private readonly Transport _inner;
    private readonly TlsEndpoint _endpoint;
    private readonly TransportStream _stream;
    private readonly ClientStream _ssl;
    private bool _charged;
    private bool _open;

    public TlsTransport(Transport inner, TlsEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
        _endpoint = endpoint;
        _stream = new TransportStream(inner);
        _ssl = new ClientStream(_stream, this);
        Client = inner.Client;
        Local = inner.Local;
    }

    /// <summary>The server whose certificate was used. Known after <see cref="OpenAsync"/>.</summary>
    public TlsServer Server { get; private set; } = null!;

    /// <summary>The name the client asked for, in lower case, or null.</summary>
    public string? ServerName { get; private set; }

    public SslProtocols Protocol { get; private set; }

    public TlsCipherSuite CipherSuite { get; private set; }

    /// <summary>The client's certificate. Whether it is valid is a separate question.</summary>
    public X509Certificate2? ClientCertificate { get; private set; }

    /// <summary>Whether <see cref="ClientCertificate"/> passed every check of <see cref="Server"/>.</summary>
    public bool IsClientVerified => ClientCertificate is not null && ClientProblem is null;

    /// <summary>Why the client's certificate is not valid, or null.</summary>
    public string? ClientProblem { get; private set; }

    public override async ValueTask<OpenResult> OpenAsync()
    {
        // Memory for the handshake is used only once the client has said something.
        if (await _inner.WaitForDataAsync().ConfigureAwait(false) is { Ok: false })
        {
            return new OpenResult(false, null);
        }

        if (!_endpoint.Budget.TryCharge(MemoryUse.Tls, BytesPerConnection))
        {
            return new OpenResult(false, "the memory budget is used up");
        }

        _charged = true;
        LinkedListNode<TlsTransport> place = _endpoint.Gate.Enter(this);
        try
        {
            await _ssl.AuthenticateAsServerAsync(SelectAsync, this, CancellationToken.None).ConfigureAwait(false);
            Protocol = _ssl.SslProtocol;
            CipherSuite = _ssl.NegotiatedCipherSuite;
            if (Server.Verification != ClientVerification.Off)
            {
                ClientCertificate = _ssl.RemoteCertificate as X509Certificate2;
            }

            _open = true;
            return new OpenResult(_stream.Error == SocketError.Success, null);
        }
        catch (Exception e)
        {
            // Clients cause many kinds of exceptions here, and all of them mean the same.
            return new OpenResult(false, _stream.Error != SocketError.Success ? "the connection was closed" : (e.InnerException ?? e).Message);
        }
        finally
        {
            _endpoint.Gate.Leave(place);
        }
    }

    public override ValueTask<IoResult> WaitForDataAsync() => ReceiveAsync(Memory<byte>.Empty);

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<IoResult> ReceiveAsync(Memory<byte> buffer)
    {
        try
        {
            int count = await _ssl.ReadAsync(buffer).ConfigureAwait(false);
            return new IoResult(count, _stream.Error);
        }
        catch (Exception e) when (e is IOException or AuthenticationException or ObjectDisposedException or InvalidOperationException)
        {
            return new IoResult(0, Failure);
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    public override async ValueTask<IoResult> SendAsync(ReadOnlyMemory<byte> data)
    {
        // One record at a time, so that after a failure the bytes counted as sent are really sent.
        int count = Math.Min(data.Length, MaxRecordBytes);
        try
        {
            await _ssl.WriteAsync(data[..count]).ConfigureAwait(false);
            return _stream.Error == SocketError.Success ? new IoResult(count, SocketError.Success) : new IoResult(0, _stream.Error);
        }
        catch (Exception e) when (e is IOException or AuthenticationException or ObjectDisposedException or InvalidOperationException)
        {
            return new IoResult(0, Failure);
        }
    }

    public override async ValueTask ShutdownSendAsync()
    {
        if (_open)
        {
            try
            {
                // Tells the client that the response was not cut off by somebody in between.
                await _ssl.ShutdownAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or AuthenticationException or ObjectDisposedException or InvalidOperationException)
            {
                // The client is already gone.
            }
        }

        await _inner.ShutdownSendAsync().ConfigureAwait(false);
    }

    public override void Close() => _inner.Close();

    public override void Abort() => _inner.Abort();

    /// <summary>Remembers the result of the checks. The request is refused later, with an explanation.</summary>
    internal static bool CheckClient(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        TlsTransport transport = ((ClientStream)sender).Owner;
        if (certificate is null)
        {
            return true;
        }

        if (transport.Server.Verification == ClientVerification.OptionalNoCa)
        {
            transport.ClientProblem = "not checked";
        }
        else if (errors != SslPolicyErrors.None || chain is null)
        {
            string details = string.Join(", ", chain?.ChainStatus.Select(s => s.Status.ToString()).Distinct() ?? []);
            transport.ClientProblem = details.Length > 0 ? details : errors.ToString();
        }
        else if (chain.ChainElements.Count - 1 > transport.Server.VerificationDepth)
        {
            transport.ClientProblem = "the certificate chain is too long";
        }
        else
        {
            transport.ClientProblem = null;
        }

        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _ssl.Dispose();
            _stream.Dispose();
            ClientCertificate?.Dispose();
            _inner.Dispose();
            if (_charged)
            {
                _charged = false;
                _endpoint.Budget.Release(MemoryUse.Tls, BytesPerConnection);
            }
        }
    }

    private SocketError Failure => _stream.Error == SocketError.Success ? SocketError.ConnectionReset : _stream.Error;

    private static ValueTask<SslServerAuthenticationOptions> SelectAsync(
        SslStream stream, SslClientHelloInfo hello, object? state, CancellationToken cancellation)
    {
        var transport = (TlsTransport)state!;
        transport.ServerName = NameOf(hello.ServerName);
        TlsServer? server = transport._endpoint.Select(transport.ServerName);
        if (server?.Options is null)
        {
            throw new AuthenticationException($"no certificate is configured for \"{transport.ServerName}\"");
        }

        transport.Server = server;
        return new ValueTask<SslServerAuthenticationOptions>(server.Options);
    }

    /// <summary>SslStream decodes international names. The Host header and the configuration use the encoded form.</summary>
    private static string? NameOf(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        try
        {
            return (Ascii.IsValid(name) ? name : new IdnMapping().GetAscii(name)).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Lets the certificate check find its connection.</summary>
    private sealed class ClientStream(Stream inner, TlsTransport owner) : SslStream(inner, leaveInnerStreamOpen: true)
    {
        public TlsTransport Owner => owner;
    }
}
