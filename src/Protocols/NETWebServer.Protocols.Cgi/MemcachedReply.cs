using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace NETWebServer.Protocols.Cgi;

public enum MemcachedStatus
{
    NeedMore,
    Found,
    NotFound,
    Error,
}

/// <summary>The "get" command of memcached.</summary>
public static class MemcachedReply
{
    public const int MaxKeyBytes = 250;

    /// <summary>The longest first line of an answer to one key.</summary>
    public const int MaxLineBytes = MaxKeyBytes + 48;

    private static readonly SearchValues<byte> Unsafe = SearchValues.Create([.. Enumerable.Range(0, 33).Select(i => (byte)i), (byte)'%', 127]);

    /// <summary>
    /// Makes a key that is safe to send, so that no value can start another command. Special
    /// characters are escaped as nginx does it. A key that is too long becomes a hash.
    /// </summary>
    public static byte[] MakeKey(ReadOnlySpan<byte> value)
    {
        var key = new List<byte>(value.Length);
        foreach (byte b in value)
        {
            if (Unsafe.Contains(b))
            {
                key.Add((byte)'%');
                key.Add((byte)"0123456789ABCDEF"[b >> 4]);
                key.Add((byte)"0123456789ABCDEF"[b & 15]);
            }
            else
            {
                key.Add(b);
            }
        }

        return key.Count <= MaxKeyBytes ? [.. key] : [.. "sha256-"u8, .. Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA256.HashData(value)))];
    }

    /// <summary>Reads "VALUE key flags length" or "END".</summary>
    public static MemcachedStatus Read(ReadOnlySpan<byte> input, ReadOnlySpan<byte> key, out int consumed, out uint flags, out long length)
    {
        consumed = 0;
        flags = 0;
        length = 0;
        int end = input.IndexOf("\r\n"u8);
        if (end < 0)
        {
            return input.Length >= MaxLineBytes ? MemcachedStatus.Error : MemcachedStatus.NeedMore;
        }

        consumed = end + 2;
        ReadOnlySpan<byte> line = input[..end];
        if (line.SequenceEqual("END"u8))
        {
            return MemcachedStatus.NotFound;
        }

        // An answer for another key would be somebody else's data.
        ReadOnlySpan<byte> start = "VALUE "u8;
        if (!line.StartsWith(start) || !line[start.Length..].StartsWith(key) || line.Length <= start.Length + key.Length || line[start.Length + key.Length] != ' ')
        {
            return MemcachedStatus.Error;
        }

        line = line[(start.Length + key.Length + 1)..];
        int space = line.IndexOf((byte)' ');
        return space > 0
            && uint.TryParse(line[..space], NumberStyles.None, CultureInfo.InvariantCulture, out flags)
            && long.TryParse(line[(space + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out length)
            ? MemcachedStatus.Found
            : MemcachedStatus.Error;
    }
}
