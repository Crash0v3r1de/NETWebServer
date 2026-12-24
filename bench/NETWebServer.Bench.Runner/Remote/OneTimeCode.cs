using System.Security.Cryptography;
using System.Text;

namespace NETWebServer.Bench.Runner.Remote;

/// <summary>
/// The code that lets the load machine in: 100 random bits as 20 characters. That is too many to
/// guess, even for someone who recorded the conversation, so no slow hash is needed.
/// </summary>
internal static class OneTimeCode
{
    // Without I, L, O and U, which are easy to misread.
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int Length = 20;

    public static string Create()
    {
        string code = RandomNumberGenerator.GetString(Alphabet, Length);
        return string.Join('-', code.Chunk(5).Select(part => new string(part)));
    }

    /// <summary>The key for a code as typed, or null if it cannot be a code.</summary>
    public static byte[]? ToKey(string typed)
    {
        ArgumentNullException.ThrowIfNull(typed);
        string code = typed.Replace("-", "", StringComparison.Ordinal).Trim().ToUpperInvariant()
            .Replace('O', '0').Replace('I', '1').Replace('L', '1');
        return code.Length == Length && code.All(Alphabet.Contains) ? SHA256.HashData(Encoding.ASCII.GetBytes(code)) : null;
    }
}
