using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace NETWebServer.Net.Tls;

/// <summary>Opens private keys that are protected with a password.</summary>
internal static class EncryptedKey
{
    private const string OldMark = "Proc-Type: 4,ENCRYPTED";
    private const string OldMethod = "DEK-Info:";

    public static bool IsEncrypted(ReadOnlySpan<char> pem) =>
        pem.Contains("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal) || pem.Contains(OldMark, StringComparison.Ordinal);

    /// <summary>Tries each line of <paramref name="passwords"/>. Returns null if none gives the key of the certificate.</summary>
    public static X509Certificate2? Open(string certificate, ReadOnlySpan<char> pem, ReadOnlySpan<char> passwords)
    {
        bool isOld = pem.Contains(OldMark, StringComparison.Ordinal);
        foreach (ReadOnlySpan<char> line in passwords.EnumerateLines())
        {
            if (line.IsEmpty)
            {
                continue;
            }

            try
            {
                return isOld ? OpenOld(certificate, pem, line) : X509Certificate2.CreateFromEncryptedPem(certificate, pem, line);
            }
            catch (Exception e) when (e is CryptographicException or ArgumentException or FormatException)
            {
                // The next one may be right.
            }
        }

        return null;
    }

    /// <summary>The form that OpenSSL wrote before version 3, which .NET does not read.</summary>
    private static X509Certificate2 OpenOld(string certificate, ReadOnlySpan<char> pem, ReadOnlySpan<char> password)
    {
        ReadOnlySpan<char> before = pem[..pem.IndexOf(OldMark, StringComparison.Ordinal)];
        ReadOnlySpan<char> label = before[(before.LastIndexOf("-----BEGIN ", StringComparison.Ordinal) + 11)..];
        label = label[..Find(label, "-----")];

        ReadOnlySpan<char> rest = pem[before.Length..];
        rest = rest[(Find(rest, OldMethod) + OldMethod.Length)..];
        int lineEnd = Find(rest, "\n");
        ReadOnlySpan<char> method = rest[..lineEnd].Trim();
        ReadOnlySpan<char> content = rest[lineEnd..Find(rest, "-----END ")];
        int comma = Find(method, ",");
        byte[] iv = Convert.FromHexString(method[(comma + 1)..]);

        using SymmetricAlgorithm cipher = CipherFor(method[..comma]);
        byte[] encrypted = new byte[content.Length];
        if (iv.Length != cipher.BlockSize / 8 || !Convert.TryFromBase64Chars(content, encrypted, out int length))
        {
            throw new CryptographicException();
        }

        byte[] secret = new byte[Encoding.UTF8.GetByteCount(password)];
        Encoding.UTF8.GetBytes(password, secret);
        byte[] key = KeyFrom(secret, iv.AsSpan(0, 8), cipher.KeySize / 8);
        byte[] plain = [];
        char[] opened = [];
        try
        {
            cipher.Key = key;
            plain = cipher.DecryptCbc(encrypted.AsSpan(0, length), iv);
            opened = PemEncoding.Write(label, plain);
            return X509Certificate2.CreateFromPem(certificate, opened);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
            Array.Clear(opened);
        }
    }

    private static int Find(ReadOnlySpan<char> text, string what)
    {
        int at = text.IndexOf(what, StringComparison.Ordinal);
        return at >= 0 ? at : throw new CryptographicException();
    }

#pragma warning disable CA5350, CA5351 // The old form of the file decides this. It only opens a local file and protects no traffic.
    private static SymmetricAlgorithm CipherFor(ReadOnlySpan<char> name)
    {
        if (name is "DES-EDE3-CBC")
        {
            return TripleDES.Create();
        }

        Aes aes = Aes.Create();
        aes.KeySize = name switch
        {
            "AES-128-CBC" => 128,
            "AES-192-CBC" => 192,
            "AES-256-CBC" => 256,
            _ => throw new CryptographicException(),
        };
        return aes;
    }

    /// <summary>OpenSSL's EVP_BytesToKey with MD5 and one round.</summary>
    private static byte[] KeyFrom(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, int size)
    {
        byte[] key = new byte[size];
        Span<byte> hash = stackalloc byte[MD5.HashSizeInBytes];
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        for (int done = 0; done < size; done += hash.Length)
        {
            if (done > 0)
            {
                md5.AppendData(hash);
            }

            md5.AppendData(password);
            md5.AppendData(salt);
            md5.GetHashAndReset(hash);
            hash[..Math.Min(hash.Length, size - done)].CopyTo(key.AsSpan(done));
        }

        CryptographicOperations.ZeroMemory(hash);
        return key;
    }
#pragma warning restore CA5350, CA5351
}
