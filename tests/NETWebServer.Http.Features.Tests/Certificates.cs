using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace NETWebServer.Http.Features.Tests;

/// <summary>Makes certificates for tests and writes them as PEM files that only this account can read.</summary>
internal sealed class Certificates : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("nws-cert-").FullName;

    public Certificates()
    {
        Root = _folder.Replace('\\', '/');
    }

    public string Root { get; }

    public static X509Certificate2 Authority(string name, X509Certificate2? parent = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        if (parent is not null)
        {
            using X509Certificate2 bare = request.Create(parent, DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(99), RandomNumberGenerator.GetBytes(8));
            return bare.CopyWithPrivateKey(key);
        }

        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(100));
    }

    public static X509Certificate2 Issue(X509Certificate2 authority, string name, bool client = false, int days = 90, int rsaBits = 0)
    {
        using AsymmetricAlgorithm key = rsaBits > 0 ? RSA.Create(rsaBits) : ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest request = key is RSA rsa
            ? new CertificateRequest($"CN={name}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            : new CertificateRequest($"CN={name}", (ECDsa)key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(client ? "1.3.6.1.5.5.7.3.2" : "1.3.6.1.5.5.7.3.1")], false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        using X509Certificate2 bare = request.Create(
            authority.SubjectName, X509SignatureGenerator.CreateForECDsa(authority.GetECDsaPrivateKey()!),
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(days), RandomNumberGenerator.GetBytes(8));
        return key is RSA own ? bare.CopyWithPrivateKey(own) : bare.CopyWithPrivateKey((ECDsa)key);
    }

    /// <summary>Writes name.pem and name.key, and returns the directives for both.</summary>
    public string Write(string file, X509Certificate2 certificate, params X509Certificate2[] chain)
    {
        File.WriteAllText(Path.Combine(_folder, file + ".pem"), string.Join('\n', chain.Prepend(certificate).Select(c => c.ExportCertificatePem())));
        string keyFile = Path.Combine(_folder, file + ".key");
        AsymmetricAlgorithm? key = (AsymmetricAlgorithm?)certificate.GetECDsaPrivateKey() ?? certificate.GetRSAPrivateKey();
        File.WriteAllText(keyFile, key?.ExportPkcs8PrivateKeyPem() ?? "");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(keyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return $"ssl_certificate {Root}/{file}.pem; ssl_certificate_key {Root}/{file}.key;";
    }

    /// <summary>Writes a file that only this account can read.</summary>
    public void WriteSecret(string file, string content)
    {
        string path = Path.Combine(_folder, file);
        File.WriteAllText(path, content);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    /// <summary>What "openssl rsa -aes256 -traditional" does with a key.</summary>
    public static string ProtectAsOldOpenSsl(string pem, string method, string password)
    {
#pragma warning disable CA5350, CA5351 // The old form of the file needs these.
        using SymmetricAlgorithm cipher = method == "DES-EDE3-CBC" ? TripleDES.Create() : Aes.Create();
        cipher.KeySize = method switch { "AES-128-CBC" => 128, "AES-256-CBC" => 256, _ => 192 };
        cipher.GenerateIV();
        byte[] end = [.. System.Text.Encoding.UTF8.GetBytes(password), .. cipher.IV[..8]];
        byte[] first = MD5.HashData(end);
        cipher.Key = ((byte[])[.. first, .. MD5.HashData([.. first, .. end])])[..(cipher.KeySize / 8)];
#pragma warning restore CA5350, CA5351
        // An "EC PARAMETERS" block may come first.
        int start = pem.LastIndexOf("-----BEGIN ", StringComparison.Ordinal);
        PemFields fields = PemEncoding.Find(pem.AsSpan(start));
        string key = pem[start..];
        string content = Convert.ToBase64String(cipher.EncryptCbc(Convert.FromBase64String(key[fields.Base64Data]), cipher.IV), Base64FormattingOptions.InsertLineBreaks);
        string label = key[fields.Label];
        return $"{pem[..start]}-----BEGIN {label}-----\nProc-Type: 4,ENCRYPTED\nDEK-Info: {method},{Convert.ToHexString(cipher.IV)}\n\n{content}\n-----END {label}-----\n";
    }

    /// <summary>.NET copies intermediate certificates to a store on Windows, where a test must not leave them.</summary>
    public static void Forget(X509Certificate2 certificate)
    {
        if (OperatingSystem.IsWindows())
        {
            // An administrator's certificates go to the store of the machine, which the user's store also shows.
            bool isAdministrator = Environment.IsPrivilegedProcess;
            using var store = new X509Store(StoreName.CertificateAuthority, isAdministrator ? StoreLocation.LocalMachine : StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Remove(certificate);
        }
    }

    /// <summary>A form that Schannel can use as a client.</summary>
    public static X509Certificate2 Usable(X509Certificate2 certificate) =>
        X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null);

    public void Dispose() => Directory.Delete(_folder, true);
}
