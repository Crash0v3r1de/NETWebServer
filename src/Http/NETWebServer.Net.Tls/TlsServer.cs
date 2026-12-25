using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace NETWebServer.Net.Tls;

/// <summary>What <c>ssl_verify_client</c> asks for.</summary>
public enum ClientVerification
{
    Off,

    /// <summary>A valid certificate is needed.</summary>
    On,

    /// <summary>A certificate is not needed, but must be valid if there is one.</summary>
    Optional,

    /// <summary>A certificate is asked for and not checked. The application must do that.</summary>
    OptionalNoCa,
}

/// <summary>What one server needs for TLS.</summary>
public sealed record TlsServerSettings
{
    /// <summary>A PEM file with the certificate, followed by its intermediate certificates.</summary>
    public string CertificateFile { get; init; } = "";

    public string KeyFile { get; init; } = "";

    public SslProtocols Protocols { get; init; } = SslProtocols.Tls12 | SslProtocols.Tls13;

    /// <summary>Whether a client may continue an earlier session.</summary>
    public bool AllowResume { get; init; } = true;

    /// <summary>The protocols that clients may choose from in the handshake, the best one first. Empty takes no part in that.</summary>
    public IReadOnlyList<string> ApplicationProtocols { get; init; } = ["http/1.1"];

    /// <summary>Refuses every handshake. For the default server, so that unknown names learn nothing.</summary>
    public bool RejectHandshake { get; init; }

    public ClientVerification Verification { get; init; }

    /// <summary>A PEM file with the authorities that may issue client certificates.</summary>
    public string? ClientAuthorityFile { get; init; }

    /// <summary>How many certificates may follow the client's own one, the authority included.</summary>
    public int VerificationDepth { get; init; } = 1;
}

/// <summary>A certificate or key cannot be used. The message says why, without anything from the key.</summary>
public sealed class TlsConfigurationException(string message) : Exception(message);

/// <summary>The certificate and rules of one server, ready for handshakes.</summary>
public sealed class TlsServer : IDisposable
{
    private readonly X509Certificate2Collection _authorities = [];
    private X509Certificate2? _certificate;

    private TlsServer(TlsServerSettings settings)
    {
        Verification = settings.Verification;
        VerificationDepth = settings.VerificationDepth;
    }

    public ClientVerification Verification { get; }

    /// <summary>Equal for servers that ask for client certificates by the same rules.</summary>
    public string ClientPolicy { get; private set; } = "";

    /// <summary>When the certificate ends, or null without a certificate.</summary>
    public DateTime? NotAfter => _certificate?.NotAfter;

    /// <summary>The certificate's subject, for logs.</summary>
    public string Subject => _certificate?.Subject ?? "";

    internal int VerificationDepth { get; }

    /// <summary>Null when every handshake is refused.</summary>
    internal SslServerAuthenticationOptions? Options { get; private set; }

    /// <exception cref="TlsConfigurationException">The files cannot be used.</exception>
    public static TlsServer Create(TlsServerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var server = new TlsServer(settings);
        try
        {
            if (!settings.RejectHandshake)
            {
                server.Load(settings);
            }

            return server;
        }
        catch
        {
            server.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        _certificate?.Dispose();
        foreach (X509Certificate2 authority in _authorities)
        {
            authority.Dispose();
        }
    }

    private void Load(TlsServerSettings settings)
    {
        X509Certificate2Collection chain = PemFiles.ReadCertificates(settings.CertificateFile);
        X509Certificate2 leaf = chain[0];
        chain.RemoveAt(0);
        _certificate = PemFiles.AddKey(leaf, settings.CertificateFile, settings.KeyFile);
        leaf.Dispose();

        PemFiles.RemoveRoots(chain);

        if (settings.Verification != ClientVerification.Off)
        {
            if (settings.ClientAuthorityFile is { } file)
            {
                _authorities.AddRange(PemFiles.ReadCertificates(file));
            }
            else if (settings.Verification != ClientVerification.OptionalNoCa)
            {
                throw new TlsConfigurationException("client certificates are checked, but no authority is given");
            }

            var policy = new StringBuilder($"{settings.Verification}/{settings.VerificationDepth}");
            foreach (string authority in _authorities.Select(a => a.GetCertHashString(HashAlgorithmName.SHA256)).Order(StringComparer.Ordinal))
            {
                policy.Append('/').Append(authority);
            }

            ClientPolicy = policy.ToString();
        }

        SslStreamCertificateContext context;
        try
        {
            context = SslStreamCertificateContext.Create(_certificate, chain, offline: true);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            throw new TlsConfigurationException($"certificate \"{settings.CertificateFile}\" cannot be used: {e.Message}");
        }

        bool verify = settings.Verification != ClientVerification.Off;
        Options = new SslServerAuthenticationOptions
        {
            ServerCertificateContext = context,
            EnabledSslProtocols = settings.Protocols,
            AllowRenegotiation = false,
            ApplicationProtocols = settings.ApplicationProtocols.Count == 0 ? null : [.. settings.ApplicationProtocols.Select(p => new SslApplicationProtocol(p))],
            ClientCertificateRequired = verify,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,

            // A resumed session would carry the result of a check that another configuration made.
            AllowTlsResume = settings.AllowResume && !verify,
        };
        if (verify)
        {
            var policy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck,
                DisableCertificateDownloads = true,
            };
            policy.CustomTrustStore.AddRange(_authorities);
            policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.2"));
            Options.CertificateChainPolicy = policy;
            Options.RemoteCertificateValidationCallback = TlsTransport.CheckClient;
        }
    }
}
