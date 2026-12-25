using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace NETWebServer.Net.Tls;

/// <summary>What is known about an encrypted connection from a client, over TCP or QUIC.</summary>
public interface ITlsConnection
{
    /// <summary>The server whose certificate was used.</summary>
    TlsServer Server { get; }

    /// <summary>The name the client asked for, in lower case, or null.</summary>
    string? ServerName { get; }

    SslProtocols Protocol { get; }

    TlsCipherSuite CipherSuite { get; }

    /// <summary>The client's certificate. Whether it is valid is a separate question.</summary>
    X509Certificate2? ClientCertificate { get; }

    /// <summary>Whether <see cref="ClientCertificate"/> passed every check of <see cref="Server"/>.</summary>
    bool IsClientVerified { get; }

    /// <summary>Why the client's certificate is not valid, or null.</summary>
    string? ClientProblem { get; }
}
