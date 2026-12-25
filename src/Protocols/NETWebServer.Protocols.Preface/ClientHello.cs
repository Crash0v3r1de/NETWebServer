using System.Buffers;
using System.Buffers.Binary;

namespace NETWebServer.Protocols.Preface;

public enum ClientHelloStatus
{
    NeedMore,

    /// <summary>The message is complete and valid.</summary>
    Done,

    /// <summary>The first bytes are not those of TLS. It is some other protocol.</summary>
    NotTls,

    /// <summary>It began as TLS and is not valid, or it is too long.</summary>
    Error,
}

/// <summary>What the first message of a TLS client says without encryption.</summary>
public readonly ref struct ClientHello
{
    /// <summary>A longer message is refused, its record headers included.</summary>
    public const int MaxBytes = 16 * 1024;

    private const int RecordHeadBytes = 5;
    private const int MessageHeadBytes = 4;
    private const int MaxNameBytes = 255;

    private static readonly SearchValues<byte> NameBytes =
        SearchValues.Create("-._0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"u8);

    /// <summary>The name of the server that the client wants, or empty.</summary>
    public ReadOnlySpan<byte> ServerName { get; private init; }

    /// <summary>The protocols that the client offers, each after a byte with its length.</summary>
    public ReadOnlySpan<byte> Protocols { get; private init; }

    /// <summary>The highest version that the client offers, for example 0x0304 for TLS 1.3.</summary>
    public int Version { get; private init; }

    /// <summary>
    /// Reads the message. Anything that could be read in two ways is an error, because the server
    /// behind the proxy will read it too.
    /// </summary>
    /// <param name="buffer">Everything received so far.</param>
    /// <param name="hello">What the message says. It points into the buffer, or into memory of its own.</param>
    public static ClientHelloStatus Parse(ReadOnlySpan<byte> buffer, out ClientHello hello)
    {
        hello = default;
        if ((buffer.Length > 0 && buffer[0] != 0x16) || (buffer.Length > 1 && buffer[1] != 3))
        {
            return ClientHelloStatus.NotTls;
        }

        // The message may be spread over several records. First find out how much of it is there.
        int position = 0;
        int have = 0;
        int need = MessageHeadBytes;
        int parts = 0;
        Span<byte> head = stackalloc byte[MessageHeadBytes];
        while (have < need)
        {
            ReadOnlySpan<byte> record = buffer[position..];
            if ((record.Length > 0 && record[0] != 0x16) || (record.Length > 1 && record[1] != 3))
            {
                return ClientHelloStatus.Error;
            }

            if (record.Length < RecordHeadBytes)
            {
                return NeedMore(buffer);
            }

            int length = BinaryPrimitives.ReadUInt16BigEndian(record[3..]);
            if (length is 0 or > 16 * 1024)
            {
                return ClientHelloStatus.Error;
            }

            ReadOnlySpan<byte> content = record.Slice(RecordHeadBytes, Math.Min(length, record.Length - RecordHeadBytes));
            for (int i = 0; i < content.Length && have + i < MessageHeadBytes; i++)
            {
                head[have + i] = content[i];
            }

            have += content.Length;
            parts++;
            if (have >= MessageHeadBytes && need == MessageHeadBytes)
            {
                need += (head[1] << 16) | (head[2] << 8) | head[3];
            }

            // Nothing else may come before the server has answered.
            if ((have > 0 && head[0] != 1) || need > MaxBytes || (have >= MessageHeadBytes && have > need))
            {
                return ClientHelloStatus.Error;
            }

            if (content.Length < length)
            {
                return NeedMore(buffer);
            }

            position += RecordHeadBytes + length;
        }

        ReadOnlySpan<byte> message = parts == 1 ? buffer.Slice(RecordHeadBytes, need) : Join(buffer, need);
        return TryRead(message[MessageHeadBytes..], out hello) ? ClientHelloStatus.Done : ClientHelloStatus.Error;
    }

    private static ClientHelloStatus NeedMore(ReadOnlySpan<byte> buffer) =>
        buffer.Length < MaxBytes ? ClientHelloStatus.NeedMore : ClientHelloStatus.Error;

    private static byte[] Join(ReadOnlySpan<byte> buffer, int length)
    {
        byte[] message = new byte[length];
        for (int written = 0; written < length;)
        {
            int count = BinaryPrimitives.ReadUInt16BigEndian(buffer[3..]);
            buffer.Slice(RecordHeadBytes, count).CopyTo(message.AsSpan(written));
            written += count;
            buffer = buffer[(RecordHeadBytes + count)..];
        }

        return message;
    }

    private static bool TryRead(ReadOnlySpan<byte> rest, out ClientHello hello)
    {
        hello = default;
        if (rest.Length < 34)
        {
            return false;
        }

        int version = BinaryPrimitives.ReadUInt16BigEndian(rest);
        rest = rest[34..];
        if (!TryTake(ref rest, 1, out ReadOnlySpan<byte> session) || session.Length > 32
            || !TryTake(ref rest, 2, out ReadOnlySpan<byte> ciphers) || ciphers.IsEmpty || ciphers.Length % 2 != 0
            || !TryTake(ref rest, 1, out ReadOnlySpan<byte> compression) || compression.IsEmpty)
        {
            return false;
        }

        ReadOnlySpan<byte> name = default;
        ReadOnlySpan<byte> protocols = default;
        ReadOnlySpan<byte> versions = default;
        if (!rest.IsEmpty)
        {
            if (!TryTake(ref rest, 2, out ReadOnlySpan<byte> extensions) || !rest.IsEmpty)
            {
                return false;
            }

            while (!extensions.IsEmpty)
            {
                if (extensions.Length < 2)
                {
                    return false;
                }

                int type = BinaryPrimitives.ReadUInt16BigEndian(extensions);
                extensions = extensions[2..];
                if (!TryTake(ref extensions, 2, out ReadOnlySpan<byte> data)
                    || !(type switch
                    {
                        0 => name.IsEmpty && TryReadName(data, out name),
                        16 => protocols.IsEmpty && TryReadProtocols(data, out protocols),
                        43 => versions.IsEmpty && TryTake(ref data, 1, out versions) && data.IsEmpty && versions.Length >= 2 && versions.Length % 2 == 0,
                        _ => true,
                    }))
                {
                    return false;
                }
            }
        }

        if (!versions.IsEmpty)
        {
            // Clients mix in numbers that mean nothing, so that servers get used to them.
            version = 0;
            for (int i = 0; i < versions.Length; i += 2)
            {
                int one = BinaryPrimitives.ReadUInt16BigEndian(versions[i..]);
                version = one is >= 0x0300 and <= 0x0304 ? Math.Max(version, one) : version;
            }
        }

        hello = new ClientHello { ServerName = name, Protocols = protocols, Version = version };
        return true;
    }

    private static bool TryReadName(ReadOnlySpan<byte> data, out ReadOnlySpan<byte> name)
    {
        name = default;

        // One name of the only type that exists.
        return TryTake(ref data, 2, out ReadOnlySpan<byte> list) && data.IsEmpty
            && !list.IsEmpty && list[0] == 0 && TryTakeAfter(list[1..], out name)
            && name.Length is > 0 and <= MaxNameBytes && !name.ContainsAnyExcept(NameBytes);

        static bool TryTakeAfter(ReadOnlySpan<byte> rest, out ReadOnlySpan<byte> value) => TryTake(ref rest, 2, out value) && rest.IsEmpty;
    }

    private static bool TryReadProtocols(ReadOnlySpan<byte> data, out ReadOnlySpan<byte> protocols)
    {
        if (!TryTake(ref data, 2, out protocols) || !data.IsEmpty || protocols.IsEmpty)
        {
            return false;
        }

        ReadOnlySpan<byte> rest = protocols;
        while (!rest.IsEmpty)
        {
            if (!TryTake(ref rest, 1, out ReadOnlySpan<byte> one) || one.IsEmpty)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Takes data that comes after its length, which has one or two bytes.</summary>
    private static bool TryTake(scoped ref ReadOnlySpan<byte> rest, int lengthBytes, out ReadOnlySpan<byte> data)
    {
        data = default;
        if (rest.Length < lengthBytes)
        {
            return false;
        }

        int length = lengthBytes == 1 ? rest[0] : BinaryPrimitives.ReadUInt16BigEndian(rest);
        if (rest.Length < lengthBytes + length)
        {
            return false;
        }

        data = rest.Slice(lengthBytes, length);
        rest = rest[(lengthBytes + length)..];
        return true;
    }
}
