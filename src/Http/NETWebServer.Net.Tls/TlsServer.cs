using System.Globalization;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using NETWebServer.Platform;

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

    /// <summary>A PEM file with the key. It may be the same file as the certificate.</summary>
    public string KeyFile { get; init; } = "";

    /// <summary>A file with passwords for the key, one on each line, or null.</summary>
    public string? PasswordFile { get; init; }

    public SslProtocols Protocols { get; init; } = SslProtocols.Tls12 | SslProtocols.Tls13;

    /// <summary>Whether a client may continue an earlier session.</summary>
    public bool AllowResume { get; init; } = true;

    /// <summary>The protocols that clients may choose from in the handshake, the best one first. Empty takes no part in that.</summary>
    public IReadOnlyList<string> ApplicationProtocols { get; init; } = ["http/1.1"];

    /// <summary>The protocol that clients can use over QUIC, or null for none.</summary>
    public string? QuicProtocol { get; init; }

    /// <summary>Refuses every handshake. For the default server, so that unknown names learn nothing.</summary>
    public bool RejectHandshake { get; init; }

    public ClientVerification Verification { get; init; }

    /// <summary>A PEM file with the authorities that may issue client certificates.</summary>
    public string? ClientAuthorityFile { get; init; }

    /// <summary>A PEM file with more authorities to trust. Clients are never sent anything from it.</summary>
    public string? TrustedAuthorityFile { get; init; }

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

    /// <summary>Identifies the certificate, or empty without one.</summary>
    public string CertificateId => _certificate?.GetCertHashString(HashAlgorithmName.SHA256) ?? "";

    /// <summary>Identifies the intermediate certificates that go with it.</summary>
    public string ChainId { get; private set; } = "";

    internal int VerificationDepth { get; }

    /// <summary>Null when every handshake is refused.</summary>
    internal SslServerAuthenticationOptions? Options { get; private set; }

    /// <summary>The same for QUIC, or null when it is refused. The check of a client's certificate is not set, because it needs the connection.</summary>
    internal SslServerAuthenticationOptions? QuicOptions { get; private set; }

    /// <exception cref="TlsConfigurationException">The files cannot be used.</exception>
    public static TlsServer Create(TlsServerSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        OpenSslSettings.Apply();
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

    /// <summary>Why a client's certificate is not valid here, or null.</summary>
    internal string? FindProblem(X509Chain? chain, SslPolicyErrors errors)
    {
        if (Verification == ClientVerification.OptionalNoCa)
        {
            return "not checked";
        }

        if (errors != SslPolicyErrors.None || chain is null)
        {
            string details = string.Join(", ", chain?.ChainStatus.Select(s => s.Status.ToString()).Distinct() ?? []);
            return details.Length > 0 ? details : errors.ToString();
        }

        return chain.ChainElements.Count - 1 > VerificationDepth ? "the certificate chain is too long" : null;
    }

    /// <summary>.NET decodes international names. The Host header and the configuration use the encoded form.</summary>
    internal static string? NameOf(string? name)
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

    private void Load(TlsServerSettings settings)
    {
        X509Certificate2Collection chain = PemFiles.ReadCertificates(settings.CertificateFile);
        X509Certificate2 leaf = chain[0];
        chain.RemoveAt(0);
        _certificate = PemFiles.AddKey(leaf, settings.CertificateFile, settings.KeyFile, settings.PasswordFile);
        leaf.Dispose();

        PemFiles.RemoveRoots(chain);
        ChainId = string.Join('/', chain.Select(c => c.GetCertHashString(HashAlgorithmName.SHA256)).Order(StringComparer.Ordinal));

        // Read even if nobody is checked, so that a broken file is found at once, as in nginx.
        foreach (string? file in (string?[])[settings.ClientAuthorityFile, settings.TrustedAuthorityFile])
        {
            if (file is not null)
            {
                _authorities.AddRange(PemFiles.ReadCertificates(file));
            }
        }

        if (settings.Verification != ClientVerification.Off)
        {
            if (_authorities.Count == 0 && settings.Verification != ClientVerification.OptionalNoCa)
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

        Options = CreateOptions(settings, context);
        Options.EnabledSslProtocols = settings.Protocols;
        Options.ApplicationProtocols = settings.ApplicationProtocols.Count == 0 ? null : [.. settings.ApplicationProtocols.Select(p => new SslApplicationProtocol(p))];
        if (settings.Verification != ClientVerification.Off)
        {
            Options.RemoteCertificateValidationCallback = TlsTransport.CheckClient;
        }

        if (settings.QuicProtocol is { } protocol)
        {
            QuicOptions = CreateOptions(settings, context);
            QuicOptions.EnabledSslProtocols = SslProtocols.Tls13;
            QuicOptions.ApplicationProtocols = [new SslApplicationProtocol(protocol)];
        }
    }

    private SslServerAuthenticationOptions CreateOptions(TlsServerSettings settings, SslStreamCertificateContext context)
    {
        bool verify = settings.Verification != ClientVerification.Off;
        var options = new SslServerAuthenticationOptions
        {
            ServerCertificateContext = context,
            AllowRenegotiation = false,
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
            options.CertificateChainPolicy = policy;
        }

        return options;
    }
}
