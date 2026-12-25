using System.Security.Cryptography;

namespace NETWebServer.Protocols.Jwt;

/// <summary>Signature algorithms, as a set. There is no "none".</summary>
[Flags]
public enum JwtAlgorithms
{
    /// <summary>The empty set.</summary>
    Empty = 0,
    RS256 = 1 << 0,
    RS384 = 1 << 1,
    RS512 = 1 << 2,
    PS256 = 1 << 3,
    PS384 = 1 << 4,
    PS512 = 1 << 5,
    ES256 = 1 << 6,
    ES384 = 1 << 7,
    ES512 = 1 << 8,
    HS256 = 1 << 9,
    HS384 = 1 << 10,
    HS512 = 1 << 11,

    Rsa = RS256 | RS384 | RS512 | PS256 | PS384 | PS512,
    EllipticCurve = ES256 | ES384 | ES512,
    Secret = HS256 | HS384 | HS512,

    /// <summary>Those where only the issuer can make a token.</summary>
    PublicKey = Rsa | EllipticCurve,
}

public static class JwtAlgorithmNames
{
    private static readonly JwtAlgorithms[] Single =
    [
        JwtAlgorithms.RS256, JwtAlgorithms.RS384, JwtAlgorithms.RS512, JwtAlgorithms.PS256, JwtAlgorithms.PS384, JwtAlgorithms.PS512,
        JwtAlgorithms.ES256, JwtAlgorithms.ES384, JwtAlgorithms.ES512, JwtAlgorithms.HS256, JwtAlgorithms.HS384, JwtAlgorithms.HS512,
    ];

    /// <summary>Finds one algorithm by its exact name, or returns the empty set.</summary>
    public static JwtAlgorithms Find(string? name) => Array.Find(Single, a => a.ToString() == name);

    internal static HashAlgorithmName HashOf(JwtAlgorithms algorithm) => algorithm switch
    {
        JwtAlgorithms.RS384 or JwtAlgorithms.PS384 or JwtAlgorithms.ES384 or JwtAlgorithms.HS384 => HashAlgorithmName.SHA384,
        JwtAlgorithms.RS512 or JwtAlgorithms.PS512 or JwtAlgorithms.ES512 or JwtAlgorithms.HS512 => HashAlgorithmName.SHA512,
        _ => HashAlgorithmName.SHA256,
    };
}
