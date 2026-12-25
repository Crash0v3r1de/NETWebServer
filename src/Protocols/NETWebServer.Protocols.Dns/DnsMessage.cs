using System.Buffers.Binary;

namespace NETWebServer.Protocols.Dns;

public enum DnsRecordType : ushort
{
    /// <summary>An IPv4 address.</summary>
    A = 1,

    /// <summary>Another name for the same thing.</summary>
    Cname = 5,

    /// <summary>An IPv6 address.</summary>
    Aaaa = 28,
}

public enum DnsStatus
{
    /// <summary>The answer was read. It may hold no address.</summary>
    Ok,

    /// <summary>It is not an answer to this question. A real one may still arrive.</summary>
    NotOurs,

    /// <summary>It did not fit into a datagram. Ask again over TCP.</summary>
    Truncated,

    /// <summary>The name does not exist.</summary>
    NoSuchName,

    /// <summary>The server could not or would not answer.</summary>
    ServerFailed,

    /// <summary>It answers this question, but it is broken.</summary>
    Malformed,
}

/// <summary>What an answer said.</summary>
/// <param name="Status">Whether the rest can be used.</param>
/// <param name="Addresses">Addresses of 4 or 16 bytes.</param>
/// <param name="Alias">The name to ask for next, if the answer ended with an alias that has no address.</param>
/// <param name="TtlSeconds">How long the answer may be kept.</param>
public sealed record DnsAnswer(DnsStatus Status, IReadOnlyList<byte[]> Addresses, string? Alias, uint TtlSeconds)
{
    internal static DnsAnswer Of(DnsStatus status) => new(status, [], null, 0);
}

/// <summary>Writes queries and reads answers, following RFC 1035.</summary>
public static class DnsMessage
{
    /// <summary>The longest query: header, name, type and class.</summary>
    public const int MaxQueryBytes = HeaderBytes + MaxNameBytes + 4;

    /// <summary>The most addresses taken from one answer.</summary>
    public const int MaxAddresses = 64;

    private const int HeaderBytes = 12;
    private const int MaxNameBytes = 255;
    private const int MaxLabelBytes = 63;
    private const int MaxAliases = 8;
    private const int MaxRecords = 512;
    private const ushort InternetClass = 1;

    /// <summary>Whether a name can be asked for. The dot at the end is optional.</summary>
    public static bool IsValidName(string name) => TryWriteName(name, new byte[MaxNameBytes], out _);

    /// <summary>Writes a query. Returns its length, or 0 if the name is not valid.</summary>
    public static int WriteQuery(Span<byte> destination, ushort id, string name, DnsRecordType type)
    {
        destination[..HeaderBytes].Clear();
        BinaryPrimitives.WriteUInt16BigEndian(destination, id);
        destination[2] = 1; // recursion desired
        destination[5] = 1; // one question
        if (!TryWriteName(name, destination[HeaderBytes..], out int length))
        {
            return 0;
        }

        Span<byte> rest = destination[(HeaderBytes + length)..];
        BinaryPrimitives.WriteUInt16BigEndian(rest, (ushort)type);
        BinaryPrimitives.WriteUInt16BigEndian(rest[2..], InternetClass);
        return HeaderBytes + length + 4;
    }

    /// <summary>Reads the answer to a query that <see cref="WriteQuery"/> made.</summary>
    public static DnsAnswer Read(ReadOnlySpan<byte> message, ReadOnlySpan<byte> query)
    {
        int questionEnd = query.Length;
        bool isOurs = message.Length >= questionEnd
            && message[..2].SequenceEqual(query[..2])
            && (message[2] & 0xF8) == 0x80
            && BinaryPrimitives.ReadUInt16BigEndian(message[4..]) == 1
            && EqualsIgnoreCase(message[HeaderBytes..(questionEnd - 4)], query[HeaderBytes..^4])
            && message[(questionEnd - 4)..questionEnd].SequenceEqual(query[^4..]);
        if (!isOurs)
        {
            return DnsAnswer.Of(DnsStatus.NotOurs);
        }

        if ((message[2] & 2) != 0)
        {
            return DnsAnswer.Of(DnsStatus.Truncated);
        }

        int code = message[3] & 15;
        if (code != 0)
        {
            return DnsAnswer.Of(code == 3 ? DnsStatus.NoSuchName : DnsStatus.ServerFailed);
        }

        var type = (DnsRecordType)BinaryPrimitives.ReadUInt16BigEndian(query[^4..]);
        return TryReadRecords(message, questionEnd, type, out DnsAnswer? answer) ? answer! : DnsAnswer.Of(DnsStatus.Malformed);
    }

    private static bool TryReadRecords(ReadOnlySpan<byte> message, int start, DnsRecordType wanted, out DnsAnswer? answer)
    {
        answer = null;
        int count = BinaryPrimitives.ReadUInt16BigEndian(message[6..]);
        if (count > MaxRecords)
        {
            return false;
        }

        byte[] name = new byte[MaxNameBytes];
        byte[] other = new byte[MaxNameBytes];
        if (!TryReadName(message, HeaderBytes, name, out int nameLength, out _))
        {
            return false;
        }

        // The records may come in any order, so each step of a chain of aliases reads all of them.
        uint ttl = uint.MaxValue;
        for (int step = 0; step <= MaxAliases; step++)
        {
            var addresses = new List<byte[]>();
            int aliasAt = -1;
            int position = start;
            for (int i = 0; i < count; i++)
            {
                if (!TryReadName(message, position, other, out int otherLength, out position) || position + 10 > message.Length)
                {
                    return false;
                }

                var type = (DnsRecordType)BinaryPrimitives.ReadUInt16BigEndian(message[position..]);
                ushort recordClass = BinaryPrimitives.ReadUInt16BigEndian(message[(position + 2)..]);
                uint recordTtl = BinaryPrimitives.ReadUInt32BigEndian(message[(position + 4)..]);
                int length = BinaryPrimitives.ReadUInt16BigEndian(message[(position + 8)..]);
                position += 10;
                if (position + length > message.Length)
                {
                    return false;
                }

                int data = position;
                position += length;
                if (recordClass != InternetClass || !EqualsIgnoreCase(name.AsSpan(0, nameLength), other.AsSpan(0, otherLength)))
                {
                    continue;
                }

                if (type == wanted)
                {
                    if (length != (wanted == DnsRecordType.A ? 4 : 16))
                    {
                        return false;
                    }

                    if (addresses.Count < MaxAddresses)
                    {
                        addresses.Add(message.Slice(data, length).ToArray());
                    }
                }
                else if (type == DnsRecordType.Cname)
                {
                    aliasAt = data;
                }
                else
                {
                    continue;
                }

                // RFC 2181, section 8: a value with the first bit set means zero.
                ttl = Math.Min(ttl, recordTtl > int.MaxValue ? 0 : recordTtl);
            }

            if (addresses.Count > 0 || aliasAt < 0)
            {
                answer = new DnsAnswer(DnsStatus.Ok, addresses, addresses.Count == 0 && step > 0 ? NameToText(name.AsSpan(0, nameLength)) : null, ttl == uint.MaxValue ? 0 : ttl);
                return true;
            }

            if (!TryReadName(message, aliasAt, name, out nameLength, out _))
            {
                return false;
            }
        }

        return false;
    }

    private static bool TryWriteName(string name, Span<byte> destination, out int length)
    {
        ArgumentNullException.ThrowIfNull(name);
        length = 0;
        ReadOnlySpan<char> text = name.EndsWith('.') ? name.AsSpan(0, name.Length - 1) : name;

        // One byte for the length of the first label and one for the end.
        if (text.IsEmpty || text.Length + 2 > MaxNameBytes)
        {
            return false;
        }

        foreach (Range part in text.Split('.'))
        {
            ReadOnlySpan<char> label = text[part];
            if (label.IsEmpty || label.Length > MaxLabelBytes)
            {
                return false;
            }

            destination[length++] = (byte)label.Length;
            foreach (char c in label)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                {
                    return false;
                }

                destination[length++] = (byte)c;
            }
        }

        destination[length++] = 0;
        return true;
    }

    /// <summary>Copies a name without compression.</summary>
    private static bool TryReadName(ReadOnlySpan<byte> message, int position, Span<byte> destination, out int length, out int end)
    {
        length = 0;
        end = -1;
        int limit = message.Length;
        while (position < limit)
        {
            int size = message[position];
            if ((size & 0xC0) == 0xC0)
            {
                if (position + 2 > message.Length)
                {
                    return false;
                }

                int target = BinaryPrimitives.ReadUInt16BigEndian(message[position..]) & 0x3FFF;
                end = end < 0 ? position + 2 : end;
                if (target >= position)
                {
                    return false;
                }

                // Each jump must go further back than the last, so a name cannot go in circles.
                limit = position;
                position = target;
                continue;
            }

            if (size > MaxLabelBytes || position + 1 + size > limit || length + 1 + size > destination.Length)
            {
                return false;
            }

            message.Slice(position, size + 1).CopyTo(destination[length..]);
            length += size + 1;
            position += size + 1;
            if (size == 0)
            {
                end = end < 0 ? position : end;
                return true;
            }
        }

        return false;
    }

    /// <summary>The text of a name, or null if it contains characters that a host name cannot have.</summary>
    private static string? NameToText(ReadOnlySpan<byte> name)
    {
        var text = new System.Text.StringBuilder(name.Length);
        while (name.Length > 1)
        {
            text.Append(text.Length > 0 ? "." : "");
            foreach (byte b in name.Slice(1, name[0]))
            {
                if (!char.IsAsciiLetterOrDigit((char)b) && b is not ((byte)'-' or (byte)'_'))
                {
                    return null;
                }

                text.Append((char)b);
            }

            name = name[(name[0] + 1)..];
        }

        return text.Length > 0 ? text.ToString() : null;
    }

    // Lengths are below 64 and letters above, so a length never changes here.
    private static bool EqualsIgnoreCase(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        a.Length == b.Length && System.Text.Ascii.EqualsIgnoreCase(a, b);
}
