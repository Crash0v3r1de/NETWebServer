using System.Security.Authentication;
using NETWebServer.Configuration;
using NETWebServer.Net.Tls;
using NETWebServer.Platform;

namespace NETWebServer.Http;

/// <summary>The <c>ssl_*</c> directives of one block.</summary>
public sealed class TlsSettings : IConfigSettings
{
    private string? _certificate;
    private string? _key;
    private string? _passwords;
    private string? _authorities;
    private string? _trusted;
    private SslProtocols? _protocols;
    private ClientVerification? _verification;
    private int? _depth;
    private bool? _resume;
    private bool? _reject;

    /// <summary>The directives for the given blocks.</summary>
    public static IReadOnlyList<DirectiveSpec> DirectivesFor(params string[] contexts) =>
    [
        new("ssl_certificate", contexts, 1, 1, c => Of(c)._certificate = CertificatePath(c)),
        new("ssl_certificate_key", contexts, 1, 1, c => Of(c)._key = KeyPath(c)),
        new("ssl_password_file", contexts, 1, 1, c => Of(c)._passwords = PasswordPath(c)),
        new("ssl_protocols", contexts, 1, 6, SetProtocols),
        new("ssl_verify_client", contexts, 1, 1, SetVerification),
        new("ssl_client_certificate", contexts, 1, 1, c => Of(c)._authorities = c.Document.ResolveConfigPath(c.Arg(0))),
        new("ssl_trusted_certificate", contexts, 1, 1, c => Of(c)._trusted = c.Document.ResolveConfigPath(c.Arg(0))),
        new("ssl_verify_depth", contexts, 1, 1, c => Of(c)._depth = (int)c.Number(0, 1, 10)),
        new("ssl_session_tickets", contexts, 1, 1, c => Of(c)._resume = c.Flag(0)),
        new("ssl_prefer_server_ciphers", contexts, 1, 1, ReadCipherOrder),
        new("ssl_reject_handshake", contexts, 1, 1, c => Of(c)._reject = c.Flag(0)),
    ];

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (TlsSettings?)outer;
        _certificate ??= from?._certificate;
        _key ??= from?._key;
        _passwords ??= from?._passwords;
        _authorities ??= from?._authorities;
        _trusted ??= from?._trusted;
        _protocols ??= from?._protocols ?? DefaultProtocols;
        _verification ??= from?._verification ?? ClientVerification.Off;
        _depth ??= from?._depth ?? 1;
        _resume ??= from?._resume ?? true;
        _reject ??= from?._reject ?? false;
    }

    /// <summary>Loads the files. Reports a problem at <paramref name="location"/> and returns null if they cannot be used.</summary>
    /// <param name="location">The line that needs TLS.</param>
    /// <param name="protocols">What clients may choose from in the handshake.</param>
    /// <param name="errors">Where errors go.</param>
    /// <param name="quicProtocol">What clients can use over QUIC, or null.</param>
    internal TlsServer? Load(ConfigLocation location, IReadOnlyList<string> protocols, List<ConfigProblem> errors, string? quicProtocol = null)
    {
        if (_reject != true && (_certificate is null || _key is null))
        {
            errors.Add(new ConfigProblem(location, $"\"listen\" with \"{(quicProtocol is null ? "ssl" : "quic")}\" needs \"{(_certificate is null ? "ssl_certificate" : "ssl_certificate_key")}\""));
            return null;
        }

        if (quicProtocol is not null && !_protocols!.Value.HasFlag(SslProtocols.Tls13))
        {
            errors.Add(new ConfigProblem(location, "\"listen\" with \"quic\" needs TLSv1.3 in \"ssl_protocols\""));
            return null;
        }

        try
        {
            return TlsServer.Create(new TlsServerSettings
            {
                CertificateFile = _certificate ?? "",
                KeyFile = _key ?? "",
                PasswordFile = _passwords,
                Protocols = _protocols!.Value,
                AllowResume = _resume!.Value,
                ApplicationProtocols = protocols,
                QuicProtocol = quicProtocol,
                RejectHandshake = _reject!.Value,
                Verification = _verification!.Value,
                ClientAuthorityFile = _authorities,
                TrustedAuthorityFile = _trusted,
                VerificationDepth = _depth!.Value,
            });
        }
        catch (TlsConfigurationException e)
        {
            errors.Add(new ConfigProblem(location, e.Message));
            return null;
        }
    }

    /// <summary>TLS 1.2 and 1.3, as far as the operating system has them.</summary>
    public static SslProtocols DefaultProtocols => SystemInfo.HasTls13 ? SslProtocols.Tls12 | SslProtocols.Tls13 : SslProtocols.Tls12;

    private static TlsSettings Of(DirectiveContext context) => context.Scope.Get<TlsSettings>();

    /// <summary>Reads the path of a certificate.</summary>
    public static string CertificatePath(DirectiveContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        CheckIsPath(context);
        return context.Document.ResolveConfigPath(context.Arg(0));
    }

    /// <summary>Reads the path of a file with passwords for private keys, and reports it if others can read the file.</summary>
    public static string PasswordPath(DirectiveContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return KeyPath(context, context.Document.ResolveConfigPath(context.Arg(0)), "password file");
    }

    /// <summary>nginx also takes these forms. Without this the error would be about a missing file.</summary>
    private static void CheckIsPath(DirectiveContext context)
    {
        string value = context.Arg(0);
        if (value.Contains('$', StringComparison.Ordinal))
        {
            context.Error(0, $"\"{context.Directive.Name}\" cannot contain variables; name one file for each server");
        }
        else if (value.StartsWith("data:", StringComparison.Ordinal) || value.StartsWith("engine:", StringComparison.Ordinal) || value.StartsWith("store:", StringComparison.Ordinal))
        {
            context.Error(0, $"\"{context.Directive.Name}\" must name a PEM file; \"{value[..(value.IndexOf(':', StringComparison.Ordinal) + 1)]}\" is not supported");
        }
    }

    /// <summary>Reads the path of a private key, and reports it if others can read the file.</summary>
    public static string KeyPath(DirectiveContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        CheckIsPath(context);
        return KeyPath(context, context.Document.ResolveConfigPath(context.Arg(0)));
    }

    /// <summary>Checks a file with a secret, and reports it if others can read it. Returns the path.</summary>
    public static string KeyPath(DirectiveContext context, string path, string kind = "private key")
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            if (KeyFile.IsReadableByAll(path))
            {
                context.Error(0, $"every account on this computer can read the {kind} \"{path}\"; let only the server and administrators read it");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            context.Error(0, $"cannot read \"{path}\": {e.Message}");
        }

        ConfigScope root = context.Scope;
        while (root.Outer is { } outer)
        {
            root = outer;
        }

        root.Get<KeyFiles>().Add(path);

        return path;
    }

    /// <summary>The client's order always decides. "on" was for the time when servers still offered weak ciphers.</summary>
    private static void ReadCipherOrder(DirectiveContext context)
    {
        bool isOn = context.Flag(0);
        if (OperatingSystem.IsWindows())
        {
            context.Warn("\"ssl_prefer_server_ciphers\" has no effect; Windows decides about ciphers for the whole computer");
        }
        else if (isOn)
        {
            context.Warn("\"ssl_prefer_server_ciphers on\" has no effect; the client chooses among strong ciphers, which is faster for phones");
        }
    }

    private static void SetProtocols(DirectiveContext context) => Of(context)._protocols = ReadProtocols(context);

    /// <summary>Reads a list of protocol versions. Reports an error and returns null if it cannot be used.</summary>
    public static SslProtocols? ReadProtocols(DirectiveContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var protocols = SslProtocols.None;
        for (int i = 0; i < context.ArgCount; i++)
        {
            switch (context.Arg(i))
            {
                case "TLSv1.2":
                    protocols |= SslProtocols.Tls12;
                    break;
                case "TLSv1.3":
                    protocols |= SslProtocols.Tls13;
                    break;
                case "TLSv1" or "TLSv1.1" or "SSLv2" or "SSLv3":
                    context.Error(i, $"\"{context.Arg(i)}\" is not secure and not supported");
                    return null;
                default:
                    context.Error(i, $"unknown protocol \"{context.Arg(i)}\"; use \"TLSv1.2\" and \"TLSv1.3\"");
                    return null;
            }
        }

        if (!SystemInfo.HasTls13 && protocols.HasFlag(SslProtocols.Tls13))
        {
            if (protocols == SslProtocols.Tls13)
            {
                context.Error("TLS 1.3 is not available on this version of Windows, so no connection could be made");
                return null;
            }

            context.Warn("TLS 1.3 is not available on this version of Windows; only TLS 1.2 is used");
            protocols = SslProtocols.Tls12;
        }

        return protocols;
    }

    private static void SetVerification(DirectiveContext context)
    {
        ClientVerification? found = context.Arg(0) switch
        {
            "on" => ClientVerification.On,
            "off" => ClientVerification.Off,
            "optional" => ClientVerification.Optional,
            "optional_no_ca" => ClientVerification.OptionalNoCa,
            _ => null,
        };
        if (found is null)
        {
            context.Error(0, "\"ssl_verify_client\" must be \"on\", \"off\", \"optional\" or \"optional_no_ca\"");
        }

        Of(context)._verification = found;
    }
}

/// <summary>Every private key that the configuration names, kept in the outermost block.</summary>
public sealed class KeyFiles : IConfigSettings
{
    private readonly HashSet<string> _paths = [];

    public IReadOnlyCollection<string> Paths => _paths;

    public void Add(string path) => _paths.Add(path);

    public void InheritFrom(IConfigSettings? outer)
    {
    }
}
