namespace NETWebServer.Protocols.Http3;

/// <summary>Kinds of frames (RFC 9114, section 7.2). Receivers skip those that they do not know.</summary>
public enum Http3FrameType : long
{
    Data = 0,
    Headers = 1,
    CancelPush = 3,
    Settings = 4,
    PushPromise = 5,
    GoAway = 7,
    MaxPushId = 13,

    /// <summary>A new priority for a request (RFC 9218).</summary>
    PriorityUpdate = 0xF0700,
}

/// <summary>What a stream in one direction is for. It is the first number on the stream.</summary>
public enum Http3StreamType : long
{
    Control = 0,
    Push = 1,
    QpackEncoder = 2,
    QpackDecoder = 3,
}

/// <summary>Reasons for ending a stream or connection (RFC 9114, section 8.1, and RFC 9204, section 6).</summary>
public enum Http3Error : long
{
    None = 0x100,
    GeneralProtocol = 0x101,
    Internal = 0x102,
    StreamCreation = 0x103,
    ClosedCriticalStream = 0x104,
    FrameUnexpected = 0x105,
    Frame = 0x106,
    ExcessiveLoad = 0x107,
    Id = 0x108,
    Settings = 0x109,
    MissingSettings = 0x10A,
    RequestRejected = 0x10B,
    RequestCancelled = 0x10C,
    RequestIncomplete = 0x10D,
    Message = 0x10E,
    QpackDecompression = 0x200,
    QpackEncoderStream = 0x201,
    QpackDecoderStream = 0x202,
}

/// <summary>The kind of a frame and the length of what follows.</summary>
public readonly record struct Http3FrameHeader(Http3FrameType Type, long Length)
{
    public const int MaxSize = 2 * QuicInteger.MaxBytes;

    /// <summary>Whether the frame had a meaning in HTTP/2 that it does not have here. Nobody may send it.</summary>
    public bool IsReserved => (long)Type is 2 or 6 or 8 or 9;

    /// <summary>Reads a header. Returns zero if more bytes are needed, and otherwise how many it has.</summary>
    public static int Read(ReadOnlySpan<byte> source, out Http3FrameHeader header)
    {
        header = default;
        int first = QuicInteger.Read(source, out long type);
        int second = first == 0 ? 0 : QuicInteger.Read(source[first..], out long length) is > 0 and int size && Set(out header, type, length) ? size : 0;
        return second == 0 ? 0 : first + second;
    }

    public int Write(Span<byte> destination)
    {
        int length = QuicInteger.Write(destination, (long)Type);
        return length + QuicInteger.Write(destination[length..], Length);
    }

    private static bool Set(out Http3FrameHeader header, long type, long length)
    {
        header = new Http3FrameHeader((Http3FrameType)type, length);
        return true;
    }
}

/// <summary>The settings that each side sends first.</summary>
public static class Http3Settings
{
    /// <summary>The largest frame of settings that is read. Clients send a handful, each of at most 16 bytes.</summary>
    public const int MaxBytes = 1024;

    private const long MaxFieldSectionSize = 6;

    /// <summary>
    /// Checks the settings of a client. None of them matters to a server that uses no table and
    /// pushes nothing, but the rules about them must hold.
    /// </summary>
    public static bool IsValid(ReadOnlySpan<byte> payload)
    {
        Span<long> seen = stackalloc long[MaxBytes / 2];
        int count = 0;
        while (!payload.IsEmpty)
        {
            int first = QuicInteger.Read(payload, out long id);
            int second = first == 0 ? 0 : QuicInteger.Read(payload[first..], out _);

            // 2 to 5 are settings of HTTP/2 that must not be used here.
            if (second == 0 || id is >= 2 and <= 5 || count == seen.Length || seen[..count].Contains(id))
            {
                return false;
            }

            seen[count++] = id;
            payload = payload[(first + second)..];
        }

        return true;
    }

    /// <summary>Writes the start of the server's control stream: its type and its settings. Returns the length, at most 32.</summary>
    /// <param name="destination">At least 32 bytes.</param>
    /// <param name="maxHeadBytes">The largest header block, counted before compression.</param>
    public static int WriteControlStream(Span<byte> destination, int maxHeadBytes)
    {
        // The size of the table and the number of waiting streams are zero when they are not named.
        int length = QuicInteger.Write(destination, (long)Http3StreamType.Control);
        length += new Http3FrameHeader(
            Http3FrameType.Settings, QuicInteger.Size(MaxFieldSectionSize) + QuicInteger.Size(maxHeadBytes)).Write(destination[length..]);
        length += QuicInteger.Write(destination[length..], MaxFieldSectionSize);
        return length + QuicInteger.Write(destination[length..], maxHeadBytes);
    }
}
