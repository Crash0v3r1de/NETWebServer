using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace NETWebServer.Cache;

/// <summary>The SHA-256 of a key's text. It is the name of the file, so it must be the same after a restart.</summary>
public readonly struct CacheKey : IEquatable<CacheKey>
{
    public const int NameLength = 64;

    private readonly UInt128 _high;
    private readonly UInt128 _low;

    private CacheKey(ReadOnlySpan<byte> hash)
    {
        _high = BinaryPrimitives.ReadUInt128BigEndian(hash);
        _low = BinaryPrimitives.ReadUInt128BigEndian(hash[16..]);
    }

    public static CacheKey Of(ReadOnlySpan<byte> text)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(text, hash);
        return new CacheKey(hash);
    }

    /// <summary>The key of one variant of a response.</summary>
    /// <param name="text">The text of the main key.</param>
    /// <param name="id">What makes the list of variants unique. After a purge a new list never leads to old variants.</param>
    /// <param name="values">The values of the request headers that the response depends on.</param>
    public static CacheKey OfVariant(ReadOnlySpan<byte> text, ReadOnlySpan<byte> id, ReadOnlySpan<byte> values)
    {
        // The hash of each part has a fixed length, so nothing can move from one part into the next.
        Span<byte> parts = stackalloc byte[3 * SHA256.HashSizeInBytes];
        SHA256.HashData(text, parts);
        SHA256.HashData(id, parts[32..]);
        SHA256.HashData(values, parts[64..]);
        return Of(parts);
    }

    /// <summary>Reads the name of a file.</summary>
    public static bool TryParse(ReadOnlySpan<char> name, out CacheKey key)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        bool ok = name.Length == NameLength && !name.ContainsAnyInRange('A', 'Z')
            && Convert.FromHexString(name, hash, out _, out _) == System.Buffers.OperationStatus.Done;
        key = ok ? new CacheKey(hash) : default;
        return ok;
    }

    /// <summary>Which of a number of parts the key belongs to.</summary>
    internal int PartOf(int count) => (int)((uint)_low % (uint)count);

    public bool Equals(CacheKey other) => _high == other._high && _low == other._low;

    public override bool Equals(object? obj) => obj is CacheKey other && Equals(other);

    // Clients may choose keys. HashCode mixes in a number that differs in every process, so they
    // cannot find many that collide.
    public override int GetHashCode() => HashCode.Combine(_high, _low);

    public override string ToString() => _high.ToString("x32", CultureInfo.InvariantCulture) + _low.ToString("x32", CultureInfo.InvariantCulture);

    public static bool operator ==(CacheKey left, CacheKey right) => left.Equals(right);

    public static bool operator !=(CacheKey left, CacheKey right) => !left.Equals(right);
}

/// <summary>CRC-32C, to notice files that were damaged. It is no protection against somebody who can write to the folder.</summary>
internal static class Checksum
{
    public static uint Add(uint sum, ReadOnlySpan<byte> data)
    {
        ReadOnlySpan<ulong> words = MemoryMarshal.Cast<byte, ulong>(data);
        foreach (ulong word in words)
        {
            sum = System.Numerics.BitOperations.Crc32C(sum, BitConverter.IsLittleEndian ? word : BinaryPrimitives.ReverseEndianness(word));
        }

        foreach (byte b in data[(words.Length * sizeof(ulong))..])
        {
            sum = System.Numerics.BitOperations.Crc32C(sum, b);
        }

        return sum;
    }
}
