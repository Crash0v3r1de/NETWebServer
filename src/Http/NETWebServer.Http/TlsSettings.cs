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
    private string? _authorities;
    private SslProtocols? _protocols;
    private ClientVerification? _verification;
    private int? _depth;
    private bool? _resume;
    private bool? _reject;

    /// <summary>The directives for the given blocks.</summary>
    public static IReadOnlyList<DirectiveSpec> DirectivesFor(params string[] contexts) =>
    [
        new("ssl_certificate", contexts, 1, 1, c => Of(c)._certificate = c.Document.ResolveConfigPath(c.Arg(0))),
        new("ssl_certificate_key", contexts, 1, 1, SetKey),
        new("ssl_protocols", contexts, 1, 6, SetProtocols),
        new("ssl_verify_client", contexts, 1, 1, SetVerification),
        new("ssl_client_certificate", contexts, 1, 1, c => Of(c)._authorities = c.Document.ResolveConfigPath(c.Arg(0))),
        new("ssl_verify_depth", contexts, 1, 1, c => Of(c)._depth = (int)c.Number(0, 1, 10)),
        new("ssl_session_tickets", contexts, 1, 1, c => Of(c)._resume = c.Flag(0)),
        new("ssl_reject_handshake", contexts, 1, 1, c => Of(c)._reject = c.Flag(0)),
    ];

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (TlsSettings?)outer;
        _certificate ??= from?._certificate;
        _key ??= from?._key;
        _authorities ??= from?._authorities;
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
                Protocols = _protocols!.Value,
                AllowResume = _resume!.Value,
                ApplicationProtocols = protocols,
                QuicProtocol = quicProtocol,
                RejectHandshake = _reject!.Value,
                Verification = _verification!.Value,
                ClientAuthorityFile = _authorities,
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

    private static void SetKey(DirectiveContext context) => Of(context)._key = KeyPath(context);

    /// <summary>Reads the path of a private key, and reports it if others can read the file.</summary>
    public static string KeyPath(DirectiveContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return KeyPath(context, context.Document.ResolveConfigPath(context.Arg(0)));
    }

    /// <summary>Checks a file with a secret, and reports it if others can read it. Returns the path.</summary>
    public static string KeyPath(DirectiveContext context, string path)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            switch (KeyFile.ExposureOf(path))
            {
                case KeyExposure.Everyone:
                    context.Error(0, $"every account can read the private key \"{path}\"; let only the server and administrators read it");
                    break;
                case KeyExposure.LocalUsers:
                    context.Warn($"all users of this computer can read the private key \"{path}\"; let only the server and administrators read it");
                    break;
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
