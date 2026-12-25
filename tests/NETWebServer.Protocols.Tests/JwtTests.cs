using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using NETWebServer.Core;
using NETWebServer.Protocols.Jwt;

namespace NETWebServer.Protocols.Tests;

public sealed class JwtTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private readonly RSA _rsa = RSA.Create(2048);
    private readonly ECDsa _curve = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public void Dispose()
    {
        _rsa.Dispose();
        _curve.Dispose();
    }

    private static string Text(ReadOnlySpan<byte> bytes) => Base64Url.EncodeToString(bytes);

    private static string Text(string json) => Text(Encoding.UTF8.GetBytes(json));

    private string RsaKey(string more = "\"kid\":\"r\"")
    {
        RSAParameters key = _rsa.ExportParameters(false);
        return $"{{\"kty\":\"RSA\",\"n\":\"{Text(key.Modulus)}\",\"e\":\"{Text(key.Exponent)}\",{more}}}";
    }

    private string CurveKey(string more = "\"kid\":\"e\"")
    {
        ECParameters key = _curve.ExportParameters(false);
        return $"{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"{Text(key.Q.X)}\",\"y\":\"{Text(key.Q.Y)}\",{more}}}";
    }

    private static JwtKeySet Keys(params string[] keys)
    {
        JwtKeySet? set = JwtKeySet.Parse(Encoding.UTF8.GetBytes($"{{\"keys\":[{string.Join(',', keys)}]}}"), out string? problem);
        Assert.Null(problem);
        return set!;
    }

    private string Sign(string header, string claims = "{\"exp\":1800000060}", HashAlgorithmName? hash = null, bool pss = false)
    {
        string signed = $"{Text(header)}.{Text(claims)}";
        byte[] data = Encoding.ASCII.GetBytes(signed);
        byte[] signature = header.Contains("ES256", StringComparison.Ordinal)
            ? _curve.SignData(data, HashAlgorithmName.SHA256)
            : _rsa.SignData(data, hash ?? HashAlgorithmName.SHA256, pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1);
        return $"{signed}.{Text(signature)}";
    }

    private static JwtSignature Check(string token, JwtKeySet keys, JwtAlgorithms allowed = JwtAlgorithms.PublicKey)
    {
        JwtToken? parsed = JwtToken.Parse(Encoding.ASCII.GetBytes(token), out string? problem);
        Assert.Null(problem);
        return parsed!.CheckSignature(keys, allowed);
    }

    [Fact]
    public void Accepts_signatures_of_every_kind()
    {
        JwtKeySet keys = Keys(RsaKey(), CurveKey());
        Assert.Equal(JwtSignature.Valid, Check(Sign("{\"alg\":\"RS256\",\"kid\":\"r\"}"), keys));
        Assert.Equal(JwtSignature.Valid, Check(Sign("{\"alg\":\"RS256\"}"), keys));
        Assert.Equal(JwtSignature.Valid, Check(Sign("{\"alg\":\"RS512\"}", hash: HashAlgorithmName.SHA512), keys));
        Assert.Equal(JwtSignature.Valid, Check(Sign("{\"alg\":\"PS384\"}", hash: HashAlgorithmName.SHA384, pss: true), keys));
        Assert.Equal(JwtSignature.Valid, Check(Sign("{\"alg\":\"ES256\",\"kid\":\"e\"}"), keys));
    }

    // RFC 7515, appendix A.1.
    [Fact]
    public void Accepts_the_example_of_the_standard()
    {
        JwtKeySet keys = Keys("{\"kty\":\"oct\",\"k\":\"AyM1SysPpbyDfgZld3umj1qzKObwVMkoqQ-EstJQLr_T-1qS0gZH75aKtMN3Yj0iPS4hcgUuTwjAzZr1Z9CAow\"}");
        const string Token = "eyJ0eXAiOiJKV1QiLA0KICJhbGciOiJIUzI1NiJ9.eyJpc3MiOiJqb2UiLA0KICJleHAiOjEzMDA4MTkzODAsDQogImh0dHA6Ly9leGFtcGxlLmNvbS9pc19yb290Ijp0cnVlfQ.dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        Assert.Equal(JwtSignature.Valid, Check(Token, keys, JwtAlgorithms.HS256));
        Assert.Equal(JwtSignature.NotAllowed, Check(Token, keys));
        Assert.Equal(JwtSignature.Invalid, Check(Token[..^2] + "Xo"[..1] + "g", keys, JwtAlgorithms.HS256));
    }

    [Fact]
    public void There_is_no_algorithm_none()
    {
        JwtKeySet keys = Keys(RsaKey());
        foreach (string name in (string[])["none", "None", "NONE", "nOnE", "", "Empty", "0", "Rsa", "RS256, PS256", "rs256", "RS256 "])
        {
            string token = $"{Text($"{{\"alg\":\"{name}\"}}")}.{Text("{}")}";
            Assert.Null(JwtToken.Parse(Encoding.ASCII.GetBytes(token + "."), out _));
            Assert.Equal(JwtSignature.NotAllowed, Check(token + ".AAAA", keys, (JwtAlgorithms)(-1)));
        }
    }

    // CVE-2015-9235 and many later ones: the public key is used as the secret of an HMAC.
    [Fact]
    public void A_public_key_is_never_a_secret()
    {
        JwtKeySet keys = Keys(RsaKey(), CurveKey());
        byte[][] secrets =
        [
            Encoding.ASCII.GetBytes(_rsa.ExportSubjectPublicKeyInfoPem()), Encoding.ASCII.GetBytes(_rsa.ExportSubjectPublicKeyInfoPem() + "\n"),
            _rsa.ExportSubjectPublicKeyInfo(), _rsa.ExportRSAPublicKey(), _rsa.ExportParameters(false).Modulus!, Encoding.ASCII.GetBytes(RsaKey()), [],
        ];
        foreach (byte[] secret in secrets)
        {
            string signed = $"{Text("{\"alg\":\"HS256\"}")}.{Text("{\"exp\":1800000060}")}";
            string token = $"{signed}.{Text(HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(signed)))}";
            Assert.Equal(JwtSignature.NotAllowed, Check(token, keys));
            Assert.Equal(JwtSignature.Invalid, Check(token, keys, JwtAlgorithms.PublicKey | JwtAlgorithms.Secret));
        }
    }

    [Fact]
    public void Algorithm_and_key_must_fit()
    {
        JwtKeySet both = Keys(RsaKey(), CurveKey());
        Assert.Equal(JwtSignature.NotAllowed, Check(Sign("{\"alg\":\"RS256\"}"), both, JwtAlgorithms.ES256));
        Assert.Equal(JwtSignature.Invalid, Check(Sign("{\"alg\":\"PS256\"}"), both));
        Assert.Equal(JwtSignature.Invalid, Check(Sign("{\"alg\":\"RS384\"}"), both));
        Assert.Equal(JwtSignature.Invalid, Check(Sign("{\"alg\":\"RS256\"}"), Keys(RsaKey("\"alg\":\"PS256\""))));
        Assert.Equal(JwtSignature.Invalid, Check(Sign("{\"alg\":\"ES256\",\"kid\":\"r\"}"), both));
        Assert.Equal(JwtSignature.UnknownKey, Check(Sign("{\"alg\":\"RS256\",\"kid\":\"other\"}"), both));
    }

    // CVE-2022-21449, "psychic signatures".
    [Fact]
    public void Signatures_of_zeros_or_a_wrong_length_do_not_fit()
    {
        JwtKeySet keys = Keys(RsaKey(), CurveKey());
        foreach ((string name, int length) in ((string, int)[])[("ES256", 64), ("ES256", 63), ("ES256", 72), ("RS256", 256), ("RS256", 1), ("RS256", 512)])
        {
            string signed = $"{Text($"{{\"alg\":\"{name}\"}}")}.{Text("{\"exp\":1800000060}")}";
            Assert.Equal(JwtSignature.Invalid, Check($"{signed}.{Text(new byte[length])}", keys));
        }
    }

    [Fact]
    public void Every_changed_letter_is_noticed()
    {
        JwtKeySet keys = Keys(CurveKey());
        byte[] token = Encoding.ASCII.GetBytes(Sign("{\"alg\":\"ES256\"}", "{\"sub\":\"a\",\"exp\":1800000060}"));
        for (int i = 0; i < token.Length; i++)
        {
            foreach (byte replacement in "AQgw_.="u8)
            {
                if (token[i] != replacement)
                {
                    byte[] changed = [.. token];
                    changed[i] = replacement;
                    Assert.NotEqual(JwtSignature.Valid, JwtToken.Parse(changed, out _)?.CheckSignature(keys, JwtAlgorithms.PublicKey));
                }
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a.b")]
    [InlineData("a.b.c.d.e")]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.e30.AA==")]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.e30.AB")]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.e30.A A")]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.e3 0.AAAA")]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.e31.AAAA")]
    [InlineData("eyJhbGciOiJSUzI1NiJ9.W10.AAAA")]
    [InlineData("bnVsbA.e30.AAAA")]
    public void Refuses_other_forms(string token) => Assert.Null(JwtToken.Parse(Encoding.ASCII.GetBytes(token), out _));

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"alg\":1}")]
    [InlineData("{\"alg\":[\"RS256\"]}")]
    [InlineData("{\"alg\":\"RS256\",\"alg\":\"none\"}")]
    [InlineData("{\"alg\":\"RS256\",\"\\u0061lg\":\"none\"}")]
    [InlineData("{\"alg\":\"RS256\",\"kid\":1}")]
    [InlineData("{\"alg\":\"RS256\",\"crit\":[\"exp\"]}")]
    [InlineData("{\"alg\":\"RS256\",\"b64\":false,\"crit\":[\"b64\"]}")]
    [InlineData("{\"alg\":\"RS256\",\"enc\":\"A256GCM\"}")]
    [InlineData("{\"alg\":\"RS256\",\"zip\":\"DEF\"}")]
    [InlineData("{\"alg\":\"RS256\"}{}")]
    [InlineData("{\"alg\":\"RS256\",}")]
    [InlineData("{\"alg\":\"\\ud800\"}")]
    public void Refuses_headers_with_two_meanings(string header) =>
        Assert.Null(JwtToken.Parse(Encoding.ASCII.GetBytes($"{Text(header)}.{Text("{}")}.AAAA"), out _));

    [Fact]
    public void Refuses_claims_with_two_meanings()
    {
        string deep = string.Concat(Enumerable.Repeat("{\"a\":", 40)) + "1" + new string('}', 40);
        foreach (string claims in (string[])["{\"sub\":\"a\",\"sub\":\"b\"}", "{\"x\":{\"y\":1,\"y\":2}}", deep, "{\"a\":\"\u0001\"}", "[]", "\"x\""])
        {
            Assert.Null(JwtToken.Parse(Encoding.ASCII.GetBytes($"{Text("{\"alg\":\"RS256\"}")}.{Text(claims)}.AAAA"), out _));
        }

        Assert.Null(JwtToken.Parse(Encoding.ASCII.GetBytes($"{Text("{\"alg\":\"RS256\"}")}.{Text([(byte)'{', (byte)'"', 0xff, (byte)'"', (byte)':', (byte)'1', (byte)'}'])}.AAAA"), out _));
        Assert.Null(JwtToken.Parse(new byte[JwtToken.MaxLength + 1], out _));
    }

    [Theory]
    [InlineData("{\"exp\":1800000001}", null)]
    [InlineData("{\"exp\":1800000000}", "it has expired")]
    [InlineData("{\"exp\":1799999999.5}", "it has expired")]
    [InlineData("{}", "it does not say when it ends")]
    [InlineData("{\"exp\":\"1900000000\"}", "a time in it is not valid")]
    [InlineData("{\"exp\":1e400}", "a time in it is not valid")]
    [InlineData("{\"exp\":-1}", "a time in it is not valid")]
    [InlineData("{\"exp\":null}", "a time in it is not valid")]
    [InlineData("{\"exp\":1800000001,\"nbf\":1800000000}", null)]
    [InlineData("{\"exp\":1800000009,\"nbf\":1800000001}", "it is not valid yet")]
    [InlineData("{\"exp\":1800000009,\"iat\":\"x\"}", "a time in it is not valid")]
    public void Checks_the_time(string claims, string? problem) => Assert.Equal(problem, Claims(claims, new JwtRules()));

    [Theory]
    [InlineData("{\"iss\":\"me\",\"aud\":\"api\"}", null)]
    [InlineData("{\"iss\":\"me\",\"aud\":[\"x\",\"api\"]}", null)]
    [InlineData("{\"iss\":\"ME\",\"aud\":\"api\"}", "it is from another issuer")]
    [InlineData("{\"iss\":[\"me\"],\"aud\":\"api\"}", "it is from another issuer")]
    [InlineData("{\"aud\":\"api\"}", "it is from another issuer")]
    [InlineData("{\"iss\":\"me\"}", "it is for another audience")]
    [InlineData("{\"iss\":\"me\",\"aud\":\"api2\"}", "it is for another audience")]
    [InlineData("{\"iss\":\"me\",\"aud\":[[\"api\"]]}", "it is for another audience")]
    public void Checks_issuer_and_audience(string claims, string? problem) =>
        Assert.Equal(problem, Claims(claims, new JwtRules { Issuers = ["you", "me"], Audiences = ["api"], NeedsExpiry = false }));

    [Fact]
    public void Clocks_may_differ_a_little()
    {
        var rules = new JwtRules { Leeway = TimeSpan.FromSeconds(5) };
        Assert.Null(Claims("{\"exp\":1799999996,\"nbf\":1800000005}", rules));
        Assert.NotNull(Claims("{\"exp\":1799999995}", rules));
        Assert.NotNull(Claims("{\"exp\":1800000100,\"nbf\":1800000006}", rules));
    }

    private static string? Claims(string claims, JwtRules rules) =>
        JwtToken.Parse(Encoding.ASCII.GetBytes($"{Text("{\"alg\":\"RS256\"}")}.{Text(claims)}.AAAA"), out _)!.CheckClaims(rules, Now);

    [Fact]
    public void Writes_claims_as_text()
    {
        JwtToken token = JwtToken.Parse(
            Encoding.ASCII.GetBytes($"{Text("{\"alg\":\"RS256\",\"kid\":\"k\"}")}.{Text("{\"s\":\"\\u00e4\",\"n\":1.50,\"b\":true,\"z\":null,\"l\":[\"a\",2],\"o\":{\"p\":{\"q\":\"r\"}},\"e\":\"\"}")}.AAAA"), out _)!;
        string Claim(params string[] path)
        {
            Span<byte> buffer = stackalloc byte[100];
            var writer = new ByteWriter(buffer);
            return token.WriteClaim(path, ref writer) ? Encoding.UTF8.GetString(writer.Written) : "-";
        }

        Assert.Equal("ä|1.50|true|-|a,2|{\"p\":{\"q\":\"r\"}}|r|-|-|-", string.Join('|', Claim("s"), Claim("n"), Claim("b"), Claim("z"), Claim("l"), Claim("o"), Claim("o", "p", "q"), Claim("e"), Claim("S"), Claim("s", "x")));
        Assert.Equal("k", token.KeyId);
    }

    [Fact]
    public void Leaves_out_keys_that_are_not_for_this()
    {
        JwtKeySet keys = Keys(RsaKey("\"use\":\"enc\""), RsaKey("\"key_ops\":[\"sign\"]"), RsaKey("\"alg\":\"RSA-OAEP\""), "{\"kty\":\"OKP\",\"crv\":\"Ed25519\",\"x\":\"AA\"}", CurveKey("\"use\":\"sig\",\"key_ops\":[\"verify\"]"));
        Assert.Equal(1, keys.Count);
        Assert.Equal(JwtAlgorithms.ES256, keys.Algorithms);
    }

    [Fact]
    public void Refuses_weak_and_damaged_keys()
    {
        using RSA small = RSA.Create(1024);
        string modulus = Text(small.ExportParameters(false).Modulus);
        string good = Text(_rsa.ExportParameters(false).Modulus);
        ECParameters point = _curve.ExportParameters(false);
        foreach (string key in (string[])
        [
            $"{{\"kty\":\"RSA\",\"n\":\"{modulus}\",\"e\":\"AQAB\"}}", $"{{\"kty\":\"RSA\",\"n\":\"{good}\",\"e\":\"AQ\"}}", $"{{\"kty\":\"RSA\",\"n\":\"{good}\",\"e\":\"Ag\"}}",
            $"{{\"kty\":\"RSA\",\"n\":\"{good}=\",\"e\":\"AQAB\"}}", "{\"kty\":\"RSA\"}", "{\"kty\":\"oct\",\"k\":\"c2VjcmV0\"}", "{\"kty\":\"oct\"}",
            $"{{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"{Text(point.Q.X)}\",\"y\":\"{Text(point.Q.X)}\"}}", $"{{\"kty\":\"EC\",\"crv\":\"P-384\",\"x\":\"{Text(point.Q.X)}\",\"y\":\"{Text(point.Q.Y)}\"}}",
            "{\"kty\":\"rsa\"}", "{}",
        ])
        {
            Assert.Null(JwtKeySet.Parse(Encoding.UTF8.GetBytes($"{{\"keys\":[{key}]}}"), out string? problem));
            Assert.Contains("no key can be used", problem, StringComparison.Ordinal);
        }

        foreach (string set in (string[])["", "[]", "{}", "{\"keys\":{}}", "{\"keys\":[1]}", "{\"keys\":[]}", $"{{\"keys\":[{RsaKey()}],\"keys\":[]}}", $"{{\"keys\":[{RsaKey("\"d\":\"AA\"")}]}}"])
        {
            Assert.Null(JwtKeySet.Parse(Encoding.UTF8.GetBytes(set), out string? problem));
            Assert.NotNull(problem);
        }
    }

    [Fact]
    public void Many_threads_may_use_a_key()
    {
        JwtKeySet keys = Keys(RsaKey(), CurveKey());
        string[] tokens = [Sign("{\"alg\":\"RS256\"}"), Sign("{\"alg\":\"ES256\"}")];
        Parallel.For(0, 400, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i => Assert.Equal(JwtSignature.Valid, Check(tokens[i % 2], keys)));
    }
}
