using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace NETWebServer.Net.Tls;

/// <summary>Reads certificates and keys from PEM files.</summary>
internal static class PemFiles
{
    private const int MaxFileBytes = 1024 * 1024;
    private const int MinRsaBits = 2048;

    public static X509Certificate2Collection ReadCertificates(string file)
    {
        var result = new X509Certificate2Collection();
        char[] text = ReadText(file);
        try
        {
            result.ImportFromPem(text);
        }
        catch (CryptographicException)
        {
            throw new TlsConfigurationException($"\"{file}\" is not a valid certificate file in PEM form");
        }

        return result.Count > 0 ? result : throw new TlsConfigurationException($"there is no certificate in \"{file}\"");
    }

    public static X509Certificate2 AddKey(X509Certificate2 certificate, string certificateFile, string keyFile)
    {
        if (certificate.GetRSAPublicKey() is { } rsa)
        {
            using (rsa)
            {
                if (rsa.KeySize < MinRsaBits)
                {
                    throw new TlsConfigurationException($"the RSA key of \"{certificateFile}\" has only {rsa.KeySize} bits; at least {MinRsaBits} are needed");
                }
            }
        }

        char[] key = ReadText(keyFile);
        try
        {
            if (key.AsSpan().Contains("ENCRYPTED", StringComparison.Ordinal))
            {
                throw new TlsConfigurationException($"the key in \"{keyFile}\" is protected with a password, which is not supported");
            }

            X509Certificate2 pair;
            try
            {
                pair = X509Certificate2.CreateFromPem(certificate.ExportCertificatePem(), key);
            }
            catch (Exception e) when (e is CryptographicException or ArgumentException)
            {
                throw new TlsConfigurationException($"the key in \"{keyFile}\" is not valid or does not belong to \"{certificateFile}\"");
            }

            if (!OperatingSystem.IsWindows())
            {
                return pair;
            }

            // Schannel can use only keys that are in a key store.
            byte[] stored = pair.Export(X509ContentType.Pkcs12);
            pair.Dispose();
            try
            {
                return X509CertificateLoader.LoadPkcs12(stored, null);
            }
            catch (CryptographicException e)
            {
                throw new TlsConfigurationException($"Windows cannot store the key in \"{keyFile}\": {e.Message}");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(stored);
            }
        }
        finally
        {
            Array.Clear(key);
        }
    }

    /// <summary>
    /// The other side has the root already or does not trust it. On Windows, .NET would also copy it
    /// to a certificate store, where it stays.
    /// </summary>
    public static void RemoveRoots(X509Certificate2Collection chain)
    {
        foreach (X509Certificate2 root in chain.Where(c => c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData)).ToList())
        {
            chain.Remove(root);
            root.Dispose();
        }
    }

    private static char[] ReadText(string file)
    {
        try
        {
            using FileStream stream = File.OpenRead(file);
            if (stream.Length > MaxFileBytes)
            {
                throw new TlsConfigurationException($"\"{file}\" is too large for a certificate or key");
            }

            byte[] bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            char[] text = Encoding.Latin1.GetChars(bytes);
            CryptographicOperations.ZeroMemory(bytes);
            return text;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new TlsConfigurationException($"cannot read \"{file}\": {e.Message}");
        }
    }
}
