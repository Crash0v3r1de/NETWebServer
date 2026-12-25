using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace NETWebServer.Http.Gateway;

/// <summary>A stored password: PBKDF2 with SHA-256, or the SHA-256 and SHA-512 forms of <c>crypt</c>.</summary>
public sealed class PasswordHash
{
    private const int DefaultIterations = 600_000;
    private const int MaxIterations = 10_000_000;
    private const int MaxRounds = 1_000_000;
    private const string Pbkdf2 = "$pbkdf2-sha256$";

    private readonly bool _isPbkdf2;
    private readonly bool _is512;
    private readonly int _rounds;
    private readonly byte[] _salt;
    private readonly byte[] _expected;

    private PasswordHash(string text, bool isPbkdf2, bool is512, int rounds, byte[] salt, byte[] expected)
    {
        Text = text;
        (_isPbkdf2, _is512, _rounds, _salt, _expected) = (isPbkdf2, is512, rounds, salt, expected);
    }

    /// <summary>The form in the file.</summary>
    public string Text { get; }

    /// <summary>Makes a new one.</summary>
    public static string Create(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, DefaultIterations, HashAlgorithmName.SHA256, 32);
        return string.Create(CultureInfo.InvariantCulture, $"{Pbkdf2}{DefaultIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}");
    }

    /// <summary>Reads the form in the file. Returns null with a reason if it is not one of the known forms.</summary>
    public static PasswordHash? Parse(string text, out string? problem)
    {
        ArgumentNullException.ThrowIfNull(text);
        problem = null;
        if (text.StartsWith(Pbkdf2, StringComparison.Ordinal))
        {
            string[] parts = text[Pbkdf2.Length..].Split('$');
            if (parts.Length == 3
                && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int iterations) && iterations is >= 10_000 and <= MaxIterations
                && FromBase64(parts[1]) is { Length: >= 8 } salt && FromBase64(parts[2]) is { Length: 32 } hash)
            {
                return new PasswordHash(text, true, false, iterations, salt, hash);
            }

            problem = "the password hash is damaged";
            return null;
        }

        if (text.StartsWith("$5$", StringComparison.Ordinal) || text.StartsWith("$6$", StringComparison.Ordinal))
        {
            string[] parts = text[3..].Split('$');
            int rounds = ShaCrypt.DefaultRounds;
            bool hasRounds = parts[0].StartsWith("rounds=", StringComparison.Ordinal);
            if (parts.Length == (hasRounds ? 3 : 2)
                && (!hasRounds || (int.TryParse(parts[0].AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out rounds) && rounds is >= 1000 and <= MaxRounds))
                && parts[^2].Length is > 0 and <= 16
                && parts[^1].Length == (text[1] == '6' ? 86 : 43))
            {
                return new PasswordHash(text, false, text[1] == '6', rounds, Encoding.UTF8.GetBytes(parts[^2]), Encoding.ASCII.GetBytes(parts[^1]));
            }

            problem = "the password hash is damaged";
            return null;
        }

        problem = "this kind of password hash is not supported, because it is weak or needs a package; make a new one with \"netwebserver --hash-password\" or \"openssl passwd -6\"";
        return null;
    }

    /// <summary>Checks a password. This is slow on purpose.</summary>
    public bool Verify(ReadOnlySpan<byte> password) => CryptographicOperations.FixedTimeEquals(
        _expected,
        _isPbkdf2
            ? Rfc2898DeriveBytes.Pbkdf2(password, _salt, _rounds, HashAlgorithmName.SHA256, _expected.Length)
            : ShaCrypt.Hash(password, _salt, _rounds, _is512));

    private static byte[]? FromBase64(string text)
    {
        byte[] result = new byte[text.Length];
        return Convert.TryFromBase64String(text, result, out int length) ? result[..length] : null;
    }
}

/// <summary>The hash that Linux uses for its own passwords ("SHA-crypt"), as "openssl passwd -5" and "-6" make it.</summary>
internal static class ShaCrypt
{
    public const int DefaultRounds = 5000;

    private const string Alphabet = "./0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>Returns the hash in the letters of <c>crypt</c>.</summary>
    public static byte[] Hash(ReadOnlySpan<byte> password, ReadOnlySpan<byte> salt, int rounds, bool is512)
    {
        HashAlgorithmName name = is512 ? HashAlgorithmName.SHA512 : HashAlgorithmName.SHA256;
        int size = is512 ? 64 : 32;
        using var hash = IncrementalHash.CreateHash(name);

        hash.AppendData(password);
        hash.AppendData(salt);
        hash.AppendData(password);
        byte[] b = hash.GetHashAndReset();

        hash.AppendData(password);
        hash.AppendData(salt);
        AppendRepeated(hash, b, password.Length);
        for (int bits = password.Length; bits > 0; bits >>= 1)
        {
            hash.AppendData((bits & 1) != 0 ? b : password);
        }

        byte[] a = hash.GetHashAndReset();

        for (int i = 0; i < password.Length; i++)
        {
            hash.AppendData(password);
        }

        byte[] p = Repeat(hash.GetHashAndReset(), password.Length);
        for (int i = 0; i < 16 + a[0]; i++)
        {
            hash.AppendData(salt);
        }

        byte[] s = Repeat(hash.GetHashAndReset(), salt.Length);
        for (int i = 0; i < rounds; i++)
        {
            hash.AppendData((i & 1) != 0 ? p : a);
            if (i % 3 != 0)
            {
                hash.AppendData(s);
            }

            if (i % 7 != 0)
            {
                hash.AppendData(p);
            }

            hash.AppendData((i & 1) != 0 ? a : p);
            hash.GetHashAndReset(a);
        }

        return Encode(a, size);
    }

    private static void AppendRepeated(IncrementalHash hash, byte[] block, int length)
    {
        for (; length > 0; length -= block.Length)
        {
            hash.AppendData(block.AsSpan(0, Math.Min(length, block.Length)));
        }
    }

    private static byte[] Repeat(byte[] block, int length)
    {
        byte[] result = new byte[length];
        for (int i = 0; i < length; i++)
        {
            result[i] = block[i % block.Length];
        }

        return result;
    }

    /// <summary>Takes the bytes in groups of three from three places that move, as the specification lists them.</summary>
    private static byte[] Encode(byte[] hash, int size)
    {
        var text = new List<byte>(86);
        (int x, int y, int z) = size == 64 ? (0, 21, 42) : (0, 10, 20);
        for (int i = 0; i < size / 3; i++)
        {
            Add(hash[x], hash[y], hash[z], 4);
            (x, y, z) = size == 64 ? (y + 1, z + 1, x + 1) : (z + 1, x + 1, y + 1);
        }

        if (size == 64)
        {
            Add(0, 0, hash[63], 2);
        }
        else
        {
            Add(0, hash[31], hash[30], 3);
        }

        return [.. text];

        void Add(byte high, byte middle, byte low, int letters)
        {
            int bits = (high << 16) | (middle << 8) | low;
            for (; letters > 0; letters--)
            {
                text.Add((byte)Alphabet[bits & 63]);
                bits >>= 6;
            }
        }
    }
}
