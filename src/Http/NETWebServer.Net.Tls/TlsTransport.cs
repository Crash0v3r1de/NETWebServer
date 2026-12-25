using System.Globalization;
using System.Net.Security;
using System.Net.Sockets;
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

/// <summary>An encrypted connection from a client.</summary>
public sealed class TlsTransport : SecureTransport
{
    private readonly TlsEndpoint _endpoint;

    public TlsTransport(Transport inner, TlsEndpoint endpoint)
        : base(inner, stream => new ClientStream(stream))
    {
        _endpoint = endpoint;
        ((ClientStream)Ssl).Owner = this;
    }

    /// <summary>The server whose certificate was used. Known after <see cref="OpenAsync"/>.</summary>
    public TlsServer Server { get; private set; } = null!;

    /// <summary>The name the client asked for, in lower case, or null.</summary>
    public string? ServerName { get; private set; }

    public SslProtocols Protocol { get; private set; }

    public TlsCipherSuite CipherSuite { get; private set; }

    /// <summary>Whether the client chose HTTP/2 in the handshake.</summary>
    public bool IsHttp2 { get; private set; }

    /// <summary>The name of the protocol that was chosen in the handshake, or empty.</summary>
    public ReadOnlyMemory<byte> ApplicationProtocol { get; private set; }

    /// <summary>The client's certificate. Whether it is valid is a separate question.</summary>
    public X509Certificate2? ClientCertificate { get; private set; }

    /// <summary>Whether <see cref="ClientCertificate"/> passed every check of <see cref="Server"/>.</summary>
    public bool IsClientVerified => ClientCertificate is not null && ClientProblem is null;

    /// <summary>Why the client's certificate is not valid, or null.</summary>
    public string? ClientProblem { get; private set; }

    public override async ValueTask<OpenResult> OpenAsync()
    {
        // Memory for the handshake is used only once the client has said something.
        if (await Inner.WaitForDataAsync().ConfigureAwait(false) is { Ok: false })
        {
            return new OpenResult(false, null);
        }

        if (!TryCharge(_endpoint.Budget))
        {
            return new OpenResult(false, "the memory budget is used up");
        }

        LinkedListNode<TlsTransport> place = _endpoint.Gate.Enter(this);
        try
        {
            await Ssl.AuthenticateAsServerAsync(SelectAsync, this, CancellationToken.None).ConfigureAwait(false);
            Protocol = Ssl.SslProtocol;
            CipherSuite = Ssl.NegotiatedCipherSuite;
            ApplicationProtocol = Ssl.NegotiatedApplicationProtocol.Protocol;
            IsHttp2 = Ssl.NegotiatedApplicationProtocol == SslApplicationProtocol.Http2;
            if (Server.Verification != ClientVerification.Off)
            {
                ClientCertificate = Ssl.RemoteCertificate as X509Certificate2;
            }

            IsOpen = true;
            return new OpenResult(StreamError == SocketError.Success, null);
        }
        catch (Exception e)
        {
            // Clients cause many kinds of exceptions here, and all of them mean the same.
            return new OpenResult(false, Describe(e));
        }
        finally
        {
            _endpoint.Gate.Leave(place);
        }
    }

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
            ClientCertificate?.Dispose();
        }

        base.Dispose(disposing);
    }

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
    private sealed class ClientStream(Stream inner) : SslStream(inner, leaveInnerStreamOpen: true)
    {
        public TlsTransport Owner { get; set; } = null!;
    }
}
