using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NETWebServer.Core;
using NETWebServer.Platform;

namespace NETWebServer.Net.Tls;

/// <summary>How to connect to a server behind the proxy with TLS.</summary>
public sealed record TlsClientSettings
{
    public SslProtocols Protocols { get; init; } = SslProtocols.Tls12 | SslProtocols.Tls13;

    /// <summary>Whether the other server must prove who it is. Without it anyone on the path can read and change the traffic.</summary>
    public bool Verify { get; init; } = true;

    /// <summary>A PEM file with the authorities to trust. Null trusts those of the operating system.</summary>
    public string? AuthorityFile { get; init; }

    /// <summary>How many intermediate certificates are allowed, or null for any number.</summary>
    public int? VerificationDepth { get; init; }

    public bool AllowResume { get; init; } = true;

    /// <summary>Whether to speak HTTP/2 with the server instead of HTTP/1.1.</summary>
    public bool Http2 { get; init; }

    /// <summary>Whether the connection is for HTTP at all. If not, the handshake says nothing about the protocol.</summary>
    public bool IsHttp { get; init; } = true;

    /// <summary>A PEM file with a certificate that proves who we are, or null.</summary>
    public string? CertificateFile { get; init; }

    public string? KeyFile { get; init; }

    /// <summary>A file with passwords for the key, one on each line, or null.</summary>
    public string? PasswordFile { get; init; }
}

/// <summary>Certificates and rules for connecting to other servers, ready for handshakes.</summary>
public sealed class TlsClient : IDisposable
{
    private readonly TlsClientSettings _settings;
    private readonly X509Certificate2Collection _authorities = [];
    private X509Certificate2? _certificate;
    private SslStreamCertificateContext? _context;

    private TlsClient(TlsClientSettings settings) => _settings = settings;

    /// <exception cref="TlsConfigurationException">The files cannot be used.</exception>
    public static TlsClient Create(TlsClientSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        OpenSslSettings.Apply();
        var client = new TlsClient(settings);
        try
        {
            if (settings.AuthorityFile is { } authorities)
            {
                client._authorities.AddRange(PemFiles.ReadCertificates(authorities));
            }

            if (settings.CertificateFile is { } file)
            {
                client.LoadCertificate(file, settings.KeyFile ?? throw new TlsConfigurationException($"there is no key for certificate \"{file}\""));
            }

            return client;
        }
        catch
        {
            client.Dispose();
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

    /// <param name="name">The name that is sent, and that the certificate must be for.</param>
    /// <param name="problem">Is told why a certificate was refused.</param>
    internal SslClientAuthenticationOptions OptionsFor(string name, Action<string> problem)
    {
        var options = new SslClientAuthenticationOptions
        {
            TargetHost = name,
            EnabledSslProtocols = _settings.Protocols,
            AllowRenegotiation = false,
            AllowTlsResume = _settings.AllowResume,
            ApplicationProtocols = !_settings.IsHttp ? null : [_settings.Http2 ? SslApplicationProtocol.Http2 : SslApplicationProtocol.Http11],
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            ClientCertificateContext = _context,
            RemoteCertificateValidationCallback = (_, _, chain, errors) => Check(chain, errors, problem),
        };
        var policy = new X509ChainPolicy
        {
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true,
        };
        policy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        if (_settings.AuthorityFile is not null)
        {
            policy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            policy.CustomTrustStore.AddRange(_authorities);
        }

        options.CertificateChainPolicy = policy;
        return options;
    }

    private bool Check(X509Chain? chain, SslPolicyErrors errors, Action<string> problem)
    {
        if (!_settings.Verify)
        {
            return true;
        }

        if (errors != SslPolicyErrors.None || chain is null)
        {
            string details = string.Join(", ", chain?.ChainStatus.Select(s => s.Status.ToString()).Distinct() ?? []);
            problem(errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) ? "it is for another name" : details.Length > 0 ? details : errors.ToString());
            return false;
        }

        // The server's own certificate and the root are not intermediate ones.
        if (chain.ChainElements.Count - 2 > _settings.VerificationDepth)
        {
            problem("the certificate chain is too long");
            return false;
        }

        return true;
    }

    private void LoadCertificate(string file, string keyFile)
    {
        X509Certificate2Collection chain = PemFiles.ReadCertificates(file);
        X509Certificate2 leaf = chain[0];
        chain.RemoveAt(0);
        _certificate = PemFiles.AddKey(leaf, file, keyFile, _settings.PasswordFile);
        leaf.Dispose();
        PemFiles.RemoveRoots(chain);
        try
        {
            _context = SslStreamCertificateContext.Create(_certificate, chain, offline: true);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            throw new TlsConfigurationException($"certificate \"{file}\" cannot be used: {e.Message}");
        }
    }
}

/// <summary>An encrypted connection to a server behind the proxy.</summary>
public sealed class TlsClientTransport(Transport inner, TlsClient client, string name, MemoryBudget budget)
    : SecureTransport(inner, stream => new SslStream(stream, leaveInnerStreamOpen: true))
{
    /// <summary>Whether the server agreed to HTTP/2 in the handshake.</summary>
    public bool IsHttp2 => IsOpen && Ssl.NegotiatedApplicationProtocol == SslApplicationProtocol.Http2;

    /// <summary>
    /// Does the handshake. Whatever the other side sends before it is part of the handshake or an
    /// error, so nobody can put plain text in front of the encrypted answer.
    /// </summary>
    public override async ValueTask<OpenResult> OpenAsync()
    {
        if (!TryCharge(budget))
        {
            return new OpenResult(false, "the memory budget is used up");
        }

        string? refused = null;
        try
        {
            await Ssl.AuthenticateAsClientAsync(client.OptionsFor(name, p => refused = p), CancellationToken.None).ConfigureAwait(false);
            IsOpen = true;
            return new OpenResult(StreamError == SocketError.Success, "the connection was closed");
        }
        catch (Exception e)
        {
            return new OpenResult(false, refused is null ? Describe(e) : $"its certificate for \"{name}\" is not valid: {refused}");
        }
    }
}
