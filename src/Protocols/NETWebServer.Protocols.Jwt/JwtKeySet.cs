using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace NETWebServer.Protocols.Jwt;

/// <summary>One key for checking signatures. Many threads may use it at the same time.</summary>
internal sealed class JwtKey
{
    private const int MinRsaBits = 2048;
    private const int MaxRsaBits = 8192;

    private readonly RSAParameters _rsa;
    private readonly ECParameters _curve;
    private readonly byte[] _secret = [];
    private readonly int _signatureBytes;

    // The objects of the platform are not made for several threads.
    private readonly ConcurrentBag<AsymmetricAlgorithm> _spare = [];

    private JwtKey(string? id, JwtAlgorithms algorithms) => (Id, Algorithms) = (id, algorithms);

    private JwtKey(string? id, JwtAlgorithms algorithms, RSAParameters rsa)
        : this(id, algorithms) => (_rsa, _signatureBytes) = (rsa, rsa.Modulus!.Length);

    private JwtKey(string? id, JwtAlgorithms algorithms, ECParameters curve)
        : this(id, algorithms) => (_curve, _signatureBytes) = (curve, curve.Q.X!.Length * 2);

    private JwtKey(string? id, JwtAlgorithms algorithms, byte[] secret)
        : this(id, algorithms) => _secret = secret;

    public string? Id { get; }

    /// <summary>What the key may be used for. Always of one family.</summary>
    public JwtAlgorithms Algorithms { get; }

    /// <summary>Reads one key. Returns null with a reason if it cannot be used here.</summary>
    public static JwtKey? Read(JsonElement json, out string? problem)
    {
        problem = null;
        string? id = StrictJson.GetString(json, "kid");
        if ((json.TryGetProperty("use", out _) && StrictJson.GetString(json, "use") != "sig")
            || (json.TryGetProperty("key_ops", out JsonElement operations) && !Allows(operations, "verify")))
        {
            problem = "it is not for signatures";
            return null;
        }

        JwtAlgorithms only = (JwtAlgorithms)(-1);
        if (json.TryGetProperty("alg", out _))
        {
            only = JwtAlgorithmNames.Find(StrictJson.GetString(json, "alg"));
        }

        JwtKey? key = StrictJson.GetString(json, "kty") switch
        {
            "RSA" => ReadRsa(json, id, only, out problem),
            "EC" => ReadCurve(json, id, only, out problem),
            "oct" => ReadSecret(json, id, only, out problem),
            _ => null,
        };
        problem = key is null ? problem ?? "its type is not supported" : key.Algorithms == JwtAlgorithms.Empty ? "its algorithm is not supported" : null;
        return problem is null ? key : null;
    }

    /// <summary>Checks a signature with an algorithm that <see cref="Algorithms"/> contains.</summary>
    public bool Verify(JwtAlgorithms algorithm, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        HashAlgorithmName hash = JwtAlgorithmNames.HashOf(algorithm);
        if ((algorithm & JwtAlgorithms.Secret) != 0)
        {
            Span<byte> expected = stackalloc byte[64];
            int length = CryptographicOperations.HmacData(hash, _secret, data, expected);
            return CryptographicOperations.FixedTimeEquals(expected[..length], signature);
        }

        if (signature.Length != _signatureBytes)
        {
            return false;
        }

        if (!_spare.TryTake(out AsymmetricAlgorithm? verifier))
        {
            verifier = _rsa.Modulus is not null ? RSA.Create(_rsa) : ECDsa.Create(_curve);
        }

        // After an error the object is not used again.
        bool valid = verifier is RSA rsa
            ? rsa.VerifyData(data, signature, hash, (algorithm & (JwtAlgorithms.PS256 | JwtAlgorithms.PS384 | JwtAlgorithms.PS512)) != 0 ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1)
            : IsNotZero(signature) && ((ECDsa)verifier).VerifyData(data, signature, hash);
        if (_spare.Count < Environment.ProcessorCount)
        {
            _spare.Add(verifier);
        }
        else
        {
            verifier.Dispose();
        }

        return valid;
    }

    /// <summary>A signature of zeros fits every message in libraries that forget to check for it.</summary>
    private static bool IsNotZero(ReadOnlySpan<byte> signature) =>
        signature[..(signature.Length / 2)].ContainsAnyExcept((byte)0) && signature[(signature.Length / 2)..].ContainsAnyExcept((byte)0);

    private static bool Allows(JsonElement operations, string wanted) =>
        operations.ValueKind == JsonValueKind.Array && operations.EnumerateArray().Any(o => StrictJson.TextOf(o) == wanted);

    private static JwtKey? ReadRsa(JsonElement json, string? id, JwtAlgorithms only, out string? problem)
    {
        byte[]? modulus = StrictJson.Decode(json, "n")?.AsSpan().TrimStart((byte)0).ToArray();
        byte[]? exponent = StrictJson.Decode(json, "e")?.AsSpan().TrimStart((byte)0).ToArray();
        problem = modulus is null or [] || exponent is null or [] || exponent.Length > 8 ? "it is damaged"
            : modulus.Length * 8 is < MinRsaBits or > MaxRsaBits || modulus[0] < 0x80 ? $"it must have {MinRsaBits} to {MaxRsaBits} bits"
            : exponent is [< 3] || exponent[^1] % 2 == 0 ? "its exponent is not safe"
            : null;
        return problem is null
            ? Try(() => RSA.Create(new RSAParameters { Modulus = modulus, Exponent = exponent }), out problem)
                ? new JwtKey(id, JwtAlgorithms.Rsa & only, new RSAParameters { Modulus = modulus, Exponent = exponent })
                : null
            : null;
    }

    private static JwtKey? ReadCurve(JsonElement json, string? id, JwtAlgorithms only, out string? problem)
    {
        (JwtAlgorithms algorithm, ECCurve curve, int size) = StrictJson.GetString(json, "crv") switch
        {
            "P-256" => (JwtAlgorithms.ES256, ECCurve.NamedCurves.nistP256, 32),
            "P-384" => (JwtAlgorithms.ES384, ECCurve.NamedCurves.nistP384, 48),
            "P-521" => (JwtAlgorithms.ES512, ECCurve.NamedCurves.nistP521, 66),
            _ => default,
        };
        if (size == 0)
        {
            problem = "its curve is not supported";
            return null;
        }

        byte[]? x = StrictJson.Decode(json, "x");
        byte[]? y = StrictJson.Decode(json, "y");
        if (x?.Length != size || y?.Length != size)
        {
            problem = "it is damaged";
            return null;
        }

        var parameters = new ECParameters { Curve = curve, Q = new ECPoint { X = x, Y = y } };
        return Try(() => ECDsa.Create(parameters), out problem) ? new JwtKey(id, algorithm & only, parameters) : null;
    }

    private static JwtKey? ReadSecret(JsonElement json, string? id, JwtAlgorithms only, out string? problem)
    {
        byte[]? secret = StrictJson.Decode(json, "k");
        JwtAlgorithms algorithms = secret?.Length switch
        {
            null => JwtAlgorithms.Empty,
            >= 64 => JwtAlgorithms.Secret,
            >= 48 => JwtAlgorithms.HS256 | JwtAlgorithms.HS384,
            >= 32 => JwtAlgorithms.HS256,
            _ => JwtAlgorithms.Empty,
        };
        problem = secret is null ? "it is damaged" : (algorithms & only) == JwtAlgorithms.Empty ? "it is shorter than its hash" : null;
        return problem is null ? new JwtKey(id, algorithms & only, secret!) : null;
    }

    /// <summary>Lets the platform check the key once, for example whether a point is on its curve.</summary>
    private static bool Try(Func<AsymmetricAlgorithm> create, out string? problem)
    {
        try
        {
            create().Dispose();
            problem = null;
            return true;
        }
        catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException)
        {
            // Windows says that a point outside of its curve is not supported.
            problem = "it is damaged";
            return false;
        }
    }
}

/// <summary>The keys of an issuer, as in RFC 7517. It never changes.</summary>
public sealed class JwtKeySet
{
    /// <summary>More keys than anybody needs. A token without the name of its key is tried with every one.</summary>
    private const int MaxKeys = 100;

    private readonly JwtKey[] _keys;

    private JwtKeySet(List<JwtKey> keys) => _keys = [.. keys];

    public int Count => _keys.Length;

    /// <summary>What all keys together can check.</summary>
    public JwtAlgorithms Algorithms => _keys.Aggregate(JwtAlgorithms.Empty, (all, k) => all | k.Algorithms);

    internal IEnumerable<JwtKey> Keys => _keys;

    /// <summary>
    /// Reads a key set. Keys for other purposes and of unknown types are left out, as the standard
    /// says. Returns null if nothing is left, or if the set is not valid.
    /// </summary>
    public static JwtKeySet? Parse(ReadOnlyMemory<byte> json, out string? problem)
    {
        if (StrictJson.ReadObject(json) is not { } root || !root.TryGetProperty("keys", out JsonElement list) || list.ValueKind != JsonValueKind.Array)
        {
            problem = "it is not a JSON object with an array \"keys\"";
            return null;
        }

        if (list.GetArrayLength() > MaxKeys)
        {
            problem = $"it has more than {MaxKeys} keys";
            return null;
        }

        var keys = new List<JwtKey>();
        string? first = null;
        foreach (JsonElement entry in list.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
            {
                problem = "a key is not an object";
                return null;
            }

            if (entry.TryGetProperty("d", out _) || entry.TryGetProperty("p", out _))
            {
                problem = "it contains a private key; whoever has it can make tokens, so replace that key";
                return null;
            }

            if (JwtKey.Read(entry, out string? reason) is { } key)
            {
                keys.Add(key);
            }
            else
            {
                first ??= reason;
            }
        }

        problem = keys.Count > 0 ? null : first is null ? "it has no keys" : $"no key can be used; the first: {first}";
        return keys.Count > 0 ? new JwtKeySet(keys) : null;
    }
}
