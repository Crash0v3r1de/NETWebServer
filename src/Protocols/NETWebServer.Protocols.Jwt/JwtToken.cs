using System.Text;
using System.Text.Json;
using NETWebServer.Core;

namespace NETWebServer.Protocols.Jwt;

public enum JwtSignature
{
    Valid,
    Invalid,

    /// <summary>The algorithm is not one of those that are allowed.</summary>
    NotAllowed,

    /// <summary>No key with the name in the token. The issuer may have a new one.</summary>
    UnknownKey,
}

/// <summary>What the claims of a token must say.</summary>
public sealed record JwtRules
{
    /// <summary>One of these must have issued it. Empty for any.</summary>
    public IReadOnlyList<string> Issuers { get; init; } = [];

    /// <summary>It must be for one of these. Empty for any.</summary>
    public IReadOnlyList<string> Audiences { get; init; } = [];

    /// <summary>How far the clocks may differ.</summary>
    public TimeSpan Leeway { get; init; }

    /// <summary>Whether a token without an end is refused.</summary>
    public bool NeedsExpiry { get; init; } = true;
}

/// <summary>A signed token. Nothing in it is true before <see cref="CheckSignature"/> says so.</summary>
public sealed class JwtToken
{
    public const int MaxLength = 16 * 1024;

    /// <summary>31 December 9999, the largest time that is a date.</summary>
    private const double LastSecond = 253402300799;

    private readonly byte[] _signed;
    private readonly byte[] _signature;
    private readonly JsonElement _header;
    private readonly JsonElement _claims;

    private JwtToken(byte[] signed, byte[] signature, JsonElement header, JsonElement claims, byte[] payload, string algorithm)
    {
        _signed = signed;
        _signature = signature;
        _header = header;
        _claims = claims;
        Payload = payload;
        AlgorithmName = algorithm;
        KeyId = StrictJson.GetString(header, "kid");
    }

    /// <summary>The claims as JSON.</summary>
    public ReadOnlyMemory<byte> Payload { get; }

    public string AlgorithmName { get; }

    public string? KeyId { get; }

    /// <summary>Reads a token. Returns null with a reason if it is malformed.</summary>
    public static JwtToken? Parse(ReadOnlySpan<byte> text, out string? problem)
    {
        if (text.Length > MaxLength)
        {
            problem = "it is too long";
            return null;
        }

        int first = text.IndexOf((byte)'.');
        int last = text.LastIndexOf((byte)'.');
        if (first < 0 || first == last || text[(first + 1)..last].Contains((byte)'.')
            || StrictJson.Decode(text[..first]) is not { } headerBytes
            || StrictJson.Decode(text[(first + 1)..last]) is not { } payload)
        {
            problem = "it does not have the form of a signed token";
            return null;
        }

        if (StrictJson.Decode(text[(last + 1)..]) is not { } signature)
        {
            problem = "it has no signature";
            return null;
        }

        if (StrictJson.ReadObject(headerBytes) is not { } header || StrictJson.ReadObject(payload) is not { } claims)
        {
            problem = "its JSON is not valid";
            return null;
        }

        if (StrictJson.GetString(header, "alg") is not { } algorithm || (header.TryGetProperty("kid", out _) && StrictJson.GetString(header, "kid") is null))
        {
            problem = "its header is not valid";
            return null;
        }

        if (header.TryGetProperty("crit", out _) || header.TryGetProperty("enc", out _) || header.TryGetProperty("zip", out _))
        {
            problem = "it uses an extension that is not supported";
            return null;
        }

        problem = null;
        return new JwtToken(text[..last].ToArray(), signature, header, claims, payload, algorithm);
    }

    public JwtSignature CheckSignature(JwtKeySet keys, JwtAlgorithms allowed)
    {
        ArgumentNullException.ThrowIfNull(keys);
        JwtAlgorithms algorithm = JwtAlgorithmNames.Find(AlgorithmName) & allowed;
        if (algorithm == JwtAlgorithms.Empty)
        {
            return JwtSignature.NotAllowed;
        }

        bool known = false;
        foreach (JwtKey key in keys.Keys)
        {
            if (KeyId is not null && key.Id is not null && KeyId != key.Id)
            {
                continue;
            }

            known = true;
            if ((key.Algorithms & algorithm) != 0 && key.Verify(algorithm, _signed, _signature))
            {
                return JwtSignature.Valid;
            }
        }

        return known ? JwtSignature.Invalid : JwtSignature.UnknownKey;
    }

    /// <summary>Checks the claims about time, issuer and audience. Returns what is wrong, or null.</summary>
    public string? CheckClaims(JwtRules rules, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(rules);
        double time = now.ToUnixTimeMilliseconds() / 1000.0;
        double leeway = rules.Leeway.TotalSeconds;
        if (!TryGetTime("exp", out double? expires) || !TryGetTime("nbf", out double? from) || !TryGetTime("iat", out _))
        {
            return "a time in it is not valid";
        }

        if (expires is null && rules.NeedsExpiry)
        {
            return "it does not say when it ends";
        }

        if (expires is not null && time >= expires + leeway)
        {
            return "it has expired";
        }

        if (from is not null && time < from - leeway)
        {
            return "it is not valid yet";
        }

        if (rules.Issuers.Count > 0 && (StrictJson.GetString(_claims, "iss") is not { } issuer || !rules.Issuers.Contains(issuer)))
        {
            return "it is from another issuer";
        }

        return rules.Audiences.Count > 0 && !IsFor(rules.Audiences) ? "it is for another audience" : null;
    }

    /// <summary>
    /// Writes a claim: text as it is, a list of plain values with commas, and anything else as
    /// JSON. Returns false if there is none.
    /// </summary>
    public bool WriteClaim(scoped ReadOnlySpan<string> path, ref ByteWriter writer) => Write(_claims, path, ref writer);

    /// <summary>The same for the header.</summary>
    public bool WriteHeader(scoped ReadOnlySpan<string> path, ref ByteWriter writer) => Write(_header, path, ref writer);

    private bool TryGetTime(string name, out double? value)
    {
        value = null;
        if (!_claims.TryGetProperty(name, out JsonElement claim))
        {
            return true;
        }

        if (claim.ValueKind != JsonValueKind.Number || !claim.TryGetDouble(out double number) || !(number is >= 0 and <= LastSecond))
        {
            return false;
        }

        value = number;
        return true;
    }

    private bool IsFor(IReadOnlyList<string> audiences)
    {
        if (!_claims.TryGetProperty("aud", out JsonElement claim))
        {
            return false;
        }

        return claim.ValueKind == JsonValueKind.Array
            ? claim.EnumerateArray().Any(a => StrictJson.TextOf(a) is { } one && audiences.Contains(one))
            : StrictJson.TextOf(claim) is { } text && audiences.Contains(text);
    }

    private static bool Write(JsonElement element, scoped ReadOnlySpan<string> path, ref ByteWriter writer)
    {
        foreach (string name in path)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
            {
                return false;
            }
        }

        if (element.ValueKind == JsonValueKind.Array && element.EnumerateArray().All(e => e.ValueKind is JsonValueKind.String or JsonValueKind.Number))
        {
            bool isFirst = true;
            foreach (JsonElement entry in element.EnumerateArray())
            {
                if (!isFirst)
                {
                    writer.Append((byte)',');
                }

                isFirst = false;
                WriteValue(entry, ref writer);
            }

            return !isFirst;
        }

        return WriteValue(element, ref writer);
    }

    private static bool WriteValue(JsonElement element, ref ByteWriter writer)
    {
        if (element.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        string text = element.ValueKind == JsonValueKind.String ? StrictJson.TextOf(element) ?? "" : element.GetRawText();
        writer.Append(Encoding.UTF8.GetBytes(text));
        return text.Length > 0;
    }
}
