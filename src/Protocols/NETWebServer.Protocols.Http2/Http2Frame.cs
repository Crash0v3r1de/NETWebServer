using System.Buffers.Binary;

namespace NETWebServer.Protocols.Http2;

public enum Http2FrameType : byte
{
    Data = 0,
    Headers = 1,
    Priority = 2,
    ResetStream = 3,
    Settings = 4,
    PushPromise = 5,
    Ping = 6,
    GoAway = 7,
    WindowUpdate = 8,
    Continuation = 9,
    PriorityUpdate = 16,
}

/// <summary>Flags have a meaning only together with the type of the frame.</summary>
[Flags]
public enum Http2Flags : byte
{
    None = 0,

    /// <summary>For DATA and HEADERS.</summary>
    EndStream = 1,

    /// <summary>For SETTINGS and PING.</summary>
    Ack = 1,

    /// <summary>For HEADERS and CONTINUATION.</summary>
    EndHeaders = 4,

    /// <summary>For DATA and HEADERS.</summary>
    Padded = 8,

    /// <summary>For HEADERS.</summary>
    Priority = 32,
}

/// <summary>The error codes of RFC 9113, section 7.</summary>
public enum Http2Error
{
    None = 0,
    Protocol = 1,
    Internal = 2,
    FlowControl = 3,
    SettingsTimeout = 4,
    StreamClosed = 5,
    FrameSize = 6,
    RefusedStream = 7,
    Cancel = 8,
    Compression = 9,
    Connect = 10,
    EnhanceYourCalm = 11,
    InadequateSecurity = 12,
    Http11Required = 13,
}

public enum Http2Setting : ushort
{
    HeaderTableSize = 1,
    EnablePush = 2,
    MaxConcurrentStreams = 3,
    InitialWindowSize = 4,
    MaxFrameSize = 5,
    MaxHeaderListSize = 6,

    /// <summary>RFC 9218: the client sends no priorities of the old kind.</summary>
    NoRfc7540Priorities = 9,
}

/// <summary>The nine bytes before every frame.</summary>
public readonly record struct Http2FrameHeader(int Length, Http2FrameType Type, Http2Flags Flags, int StreamId)
{
    public const int Size = 9;

    public bool Has(Http2Flags flag) => (Flags & flag) != 0;

    public static Http2FrameHeader Read(ReadOnlySpan<byte> source) => new(
        source[0] << 16 | source[1] << 8 | source[2],
        (Http2FrameType)source[3],
        (Http2Flags)source[4],
        BinaryPrimitives.ReadInt32BigEndian(source[5..]) & int.MaxValue);

    public void Write(Span<byte> destination)
    {
        destination[8] = (byte)StreamId;
        BinaryPrimitives.WriteUInt32BigEndian(destination, (uint)Length << 8 | (byte)Type);
        destination[4] = (byte)Flags;
        BinaryPrimitives.WriteInt32BigEndian(destination[5..], StreamId);
    }
}

/// <summary>Values that both sides start with.</summary>
public static class Http2Defaults
{
    public const int WindowSize = 65535;

    /// <summary>The largest frame that may be sent before the other side allows more. This project never allows more itself.</summary>
    public const int MaxFrameSize = 16384;

    public const int MaxAllowedFrameSize = (1 << 24) - 1;

    public const int HeaderTableSize = 4096;

    /// <summary>What a client sends first.</summary>
    public static ReadOnlySpan<byte> Preface => "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"u8;
}
