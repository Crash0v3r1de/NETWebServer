using NETWebServer.Net.Tls;

namespace NETWebServer.Http;

/// <summary>A certificate that a configuration uses, for monitoring.</summary>
/// <param name="Subject">Its name, for logs.</param>
/// <param name="NotAfter">When it ends.</param>
/// <param name="Id">Equal only for the same certificate.</param>
/// <param name="ChainId">Equal only for the same intermediate certificates.</param>
public sealed record CertificateInUse(string Subject, DateTime NotAfter, string Id, string ChainId)
{
    /// <summary>The certificates of the given servers. Those that refuse every handshake have none.</summary>
    public static IEnumerable<CertificateInUse> Of(IEnumerable<TlsServer> servers) =>
        servers.Where(s => s.NotAfter is not null).Select(s => new CertificateInUse(s.Subject, s.NotAfter!.Value, s.CertificateId, s.ChainId));
}
