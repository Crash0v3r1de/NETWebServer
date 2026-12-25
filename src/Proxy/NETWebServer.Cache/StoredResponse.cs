using System.Buffers.Binary;

namespace NETWebServer.Cache;

/// <summary>A response in the cache without its body, or the list of headers that its variants depend on. It never changes.</summary>
public sealed class StoredResponse
{
    /// <summary>Everything in front of the text parts. See <see cref="Write"/>.</summary>
    internal const int FixedBytes = 128;

    /// <summary>The part that is written again when a response is found to be still valid.</summary>
    internal const int FreshnessBytes = 64;

    /// <summary>The most a head may take in a file.</summary>
    internal const int MaxHeadBytes = 192 * 1024;

    private const int DescriptionSum = 124;
    private const int FreshnessSum = 60;
    private const ushort VariantsFlag = 1;
    private const long NoDate = long.MinValue;

    private static ReadOnlySpan<byte> Magic => "NWSCAC01"u8;

    public int Status { get; init; }

    /// <summary>The text of the key.</summary>
    public required ReadOnlyMemory<byte> Key { get; init; }

    public ReadOnlyMemory<byte> ContentType { get; init; }

    /// <summary>The entity tag with its quotes, or empty. For a list of variants, what makes the list unique.</summary>
    public ReadOnlyMemory<byte> ETag { get; init; }

    /// <summary>Seconds since 1970, or null.</summary>
    public long? LastModified { get; init; }

    /// <summary>The other headers, each as <c>name: value\r\n</c>.</summary>
    public ReadOnlyMemory<byte> Headers { get; init; }

    /// <summary>The names in its Cache-Tag header, for purging, with a space before and after each.</summary>
    public ReadOnlyMemory<byte> Tags { get; init; }

    /// <summary>For a list of variants: the names of the request headers, separated by commas.</summary>
    public ReadOnlyMemory<byte> Vary { get; init; }

    /// <summary>Whether this is only the list that leads to the variants.</summary>
    public bool IsVariantList => !Vary.IsEmpty;

    public long BodyLength { get; init; }

    internal uint BodySum { get; init; }

    internal int HeadBytes => FixedBytes + Key.Length + ContentType.Length + ETag.Length + Vary.Length + Tags.Length + Headers.Length;

    internal StoredResponse WithBody(long length, uint sum) => new()
    {
        Status = Status,
        Key = Key,
        ContentType = ContentType,
        ETag = ETag,
        LastModified = LastModified,
        Headers = Headers,
        Tags = Tags,
        Vary = Vary,
        BodyLength = length,
        BodySum = sum,
    };

    /// <summary>
    /// The start of a file. First 64 bytes about freshness, then 64 about the content, then the text
    /// parts, then the body. The first two have their own checksums, and that of the second covers
    /// the text as well. All numbers are little-endian.
    /// </summary>
    internal byte[] Write(Freshness freshness)
    {
        byte[] head = new byte[HeadBytes];
        WriteFreshness(head, freshness);
        Span<byte> part = head.AsSpan(FreshnessBytes);
        BinaryPrimitives.WriteInt32LittleEndian(part, head.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(part[4..], (ushort)Status);
        BinaryPrimitives.WriteUInt16LittleEndian(part[6..], IsVariantList ? VariantsFlag : (ushort)0);
        BinaryPrimitives.WriteInt64LittleEndian(part[8..], BodyLength);
        BinaryPrimitives.WriteInt64LittleEndian(part[16..], LastModified ?? NoDate);
        BinaryPrimitives.WriteUInt32LittleEndian(part[24..], BodySum);
        int position = FixedBytes;
        int field = FreshnessBytes + 28;
        foreach (ReadOnlyMemory<byte> text in (ReadOnlySpan<ReadOnlyMemory<byte>>)[Key, ContentType, ETag, Vary, Tags, Headers])
        {
            BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(field), text.Length);
            text.Span.CopyTo(head.AsSpan(position));
            field += sizeof(int);
            position += text.Length;
        }

        BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(DescriptionSum), SumOf(head));
        return head;
    }

    internal static void WriteFreshness(Span<byte> head, Freshness freshness)
    {
        head[..FreshnessBytes].Clear();
        Magic.CopyTo(head);
        BinaryPrimitives.WriteInt64LittleEndian(head[8..], freshness.Since);
        BinaryPrimitives.WriteInt64LittleEndian(head[16..], freshness.Until);
        BinaryPrimitives.WriteInt32LittleEndian(head[24..], freshness.WhileRevalidating);
        BinaryPrimitives.WriteInt32LittleEndian(head[28..], freshness.IfError);
        head[32] = freshness.MustRevalidate ? (byte)1 : (byte)0;
        head[33] = freshness.IsPublic ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt64LittleEndian(head[40..], freshness.Date);
        BinaryPrimitives.WriteUInt32LittleEndian(head[FreshnessSum..], Checksum.Add(0, head[..FreshnessSum]));
    }

    /// <summary>Makes the checksums fit to the rest. For tests.</summary>
    internal static void WriteSums(Span<byte> head)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(head[FreshnessSum..], Checksum.Add(0, head[..FreshnessSum]));
        BinaryPrimitives.WriteUInt32LittleEndian(head[DescriptionSum..], SumOf(head));
    }

    /// <summary>The length of the whole head, or zero if the bytes are not the start of a cache file.</summary>
    internal static int LengthOf(ReadOnlySpan<byte> start)
    {
        if (start.Length < FixedBytes || !start.StartsWith(Magic))
        {
            return 0;
        }

        int length = BinaryPrimitives.ReadInt32LittleEndian(start[FreshnessBytes..]);
        return length is >= FixedBytes and <= MaxHeadBytes ? length : 0;
    }

    /// <summary>Reads a head. Returns null if any part of it is damaged. The memory must not change afterwards.</summary>
    internal static StoredResponse? Read(ReadOnlyMemory<byte> head, out Freshness? freshness)
    {
        freshness = null;
        ReadOnlySpan<byte> bytes = head.Span;
        if (head.IsEmpty || LengthOf(bytes) != head.Length
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes[FreshnessSum..]) != Checksum.Add(0, bytes[..FreshnessSum])
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes[DescriptionSum..]) != SumOf(bytes))
        {
            return null;
        }

        Span<Range> parts = stackalloc Range[6];
        int position = FixedBytes;
        for (int i = 0; i < parts.Length; i++)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes[(FreshnessBytes + 28 + (i * sizeof(int)))..]);
            if (length < 0 || length > head.Length - position)
            {
                return null;
            }

            parts[i] = position..(position + length);
            position += length;
        }

        ReadOnlySpan<byte> part = bytes[FreshnessBytes..];
        long body = BinaryPrimitives.ReadInt64LittleEndian(part[8..]);
        long modified = BinaryPrimitives.ReadInt64LittleEndian(part[16..]);
        if (position != head.Length || body < 0)
        {
            return null;
        }

        freshness = new Freshness(
            BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]),
            BinaryPrimitives.ReadInt64LittleEndian(bytes[16..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[24..]),
            BinaryPrimitives.ReadInt32LittleEndian(bytes[28..]),
            bytes[32] != 0,
            bytes[33] != 0)
        {
            Date = BinaryPrimitives.ReadInt64LittleEndian(bytes[40..]),
        };
        return new StoredResponse
        {
            Status = BinaryPrimitives.ReadUInt16LittleEndian(part[4..]),
            BodyLength = body,
            LastModified = modified == NoDate ? null : modified,
            BodySum = BinaryPrimitives.ReadUInt32LittleEndian(part[24..]),
            Key = head[parts[0]],
            ContentType = head[parts[1]],
            ETag = head[parts[2]],
            Vary = head[parts[3]],
            Tags = head[parts[4]],
            Headers = head[parts[5]],
        };
    }

    private static uint SumOf(ReadOnlySpan<byte> head) =>
        Checksum.Add(Checksum.Add(0, head[FreshnessBytes..DescriptionSum]), head[FixedBytes..]);
}
