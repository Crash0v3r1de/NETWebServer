using System.Buffers.Binary;
using System.Globalization;

namespace NETWebServer.Protocols.Cgi;

public enum CgiProtocol
{
    FastCgi,
    Uwsgi,
    Scgi,
}

/// <summary>
/// Writes the parameters of one request into a buffer. The value of a parameter is written in
/// place, and its length is filled in afterwards.
/// </summary>
public ref struct CgiEncoder
{
    /// <summary>The bytes in front of the data in each FastCGI record.</summary>
    public const int RecordHeaderBytes = 8;

    /// <summary>The most data in one FastCGI record, and the most parameters in one uwsgi request.</summary>
    public const int MaxRecordBytes = 65535;

    // For FastCGI a "begin" record and the header of the parameters. For SCGI at most "65535:".
    private const int Reserved = 24;

    private readonly Span<byte> _buffer;
    private readonly CgiProtocol _protocol;
    private int _position = Reserved;
    private int _valueLengthAt;
    private int _valueAt;

    public CgiEncoder(Span<byte> buffer, CgiProtocol protocol)
    {
        _buffer = buffer;
        _protocol = protocol;
        IsFull = buffer.Length < Reserved;
    }

    /// <summary>Whether something did not fit. The result must not be used then.</summary>
    public bool IsFull { get; private set; }

    /// <summary>Starts a parameter and returns the room for its value.</summary>
    public Span<byte> BeginValue(scoped ReadOnlySpan<byte> name)
    {
        int lengths = _protocol switch { CgiProtocol.FastCgi => 8, CgiProtocol.Uwsgi => 4, _ => 1 };
        if (IsFull || name.Length + lengths > _buffer.Length - _position)
        {
            IsFull = true;
            return default;
        }

        Span<byte> free = _buffer[_position..];
        switch (_protocol)
        {
            case CgiProtocol.FastCgi:
                // The long form of both lengths is always allowed, and leaves no question how long they are.
                BinaryPrimitives.WriteUInt32BigEndian(free, (uint)name.Length | 0x8000_0000);
                _valueLengthAt = _position + 4;
                name.CopyTo(free[8..]);
                _valueAt = _position + 8 + name.Length;
                break;
            case CgiProtocol.Uwsgi:
                BinaryPrimitives.WriteUInt16LittleEndian(free, (ushort)name.Length);
                name.CopyTo(free[2..]);
                _valueLengthAt = _position + 2 + name.Length;
                _valueAt = _valueLengthAt + 2;
                break;
            default:
                name.CopyTo(free);
                free[name.Length] = 0;
                _valueAt = _position + name.Length + 1;
                break;
        }

        return _buffer[_valueAt..];
    }

    /// <summary>Ends the parameter after its value was written.</summary>
    public void EndValue(int length)
    {
        int end = _valueAt + length + (_protocol == CgiProtocol.Scgi ? 1 : 0);
        if (IsFull || end > _buffer.Length || length > MaxRecordBytes)
        {
            IsFull = true;
            return;
        }

        switch (_protocol)
        {
            case CgiProtocol.FastCgi:
                BinaryPrimitives.WriteUInt32BigEndian(_buffer[_valueLengthAt..], (uint)length | 0x8000_0000);
                break;
            case CgiProtocol.Uwsgi:
                BinaryPrimitives.WriteUInt16LittleEndian(_buffer[_valueLengthAt..], (ushort)length);
                break;
            default:
                _buffer[end - 1] = 0;
                break;
        }

        _position = end;
    }

    public void Add(scoped ReadOnlySpan<byte> name, scoped ReadOnlySpan<byte> value)
    {
        Span<byte> room = BeginValue(name);
        if (value.Length > room.Length)
        {
            IsFull = true;
            return;
        }

        value.CopyTo(room);
        EndValue(value.Length);
    }

    /// <summary>Writes what stands around the parameters and returns where the request is in the buffer.</summary>
    /// <param name="modifier1">For uwsgi: the kind of application.</param>
    /// <param name="modifier2">For uwsgi: a detail of it.</param>
    public Range Finish(byte modifier1 = 0, byte modifier2 = 0)
    {
        int length = _position - Reserved;
        int tail = _protocol switch { CgiProtocol.FastCgi => RecordHeaderBytes, CgiProtocol.Scgi => 1, _ => 0 };
        if (IsFull || length > MaxRecordBytes || _position + tail > _buffer.Length)
        {
            IsFull = true;
            return default;
        }

        switch (_protocol)
        {
            case CgiProtocol.FastCgi:
                WriteRecordHeader(_buffer, FastCgiRecord.BeginRequest, 8);
                Span<byte> begin = _buffer.Slice(RecordHeaderBytes, 8);
                begin.Clear();
                begin[1] = 1; // the role of a web server's application, and no wish to keep the connection
                WriteRecordHeader(_buffer[16..], FastCgiRecord.Parameters, length);
                WriteRecordHeader(_buffer[_position..], FastCgiRecord.Parameters, 0);
                return ..(_position + RecordHeaderBytes);

            case CgiProtocol.Uwsgi:
                Span<byte> head = _buffer[(Reserved - 4)..];
                head[0] = modifier1;
                BinaryPrimitives.WriteUInt16LittleEndian(head[1..], (ushort)length);
                head[3] = modifier2;
                return (Reserved - 4).._position;

            default:
                Span<byte> text = stackalloc byte[8];
                length.TryFormat(text, out int digits, default, CultureInfo.InvariantCulture);
                text[digits] = (byte)':';
                int start = Reserved - digits - 1;
                text[..(digits + 1)].CopyTo(_buffer[start..]);
                _buffer[_position] = (byte)',';
                return start..(_position + 1);
        }
    }

    /// <summary>Writes the header of a record. A record without data ends its stream.</summary>
    public static void WriteRecordHeader(Span<byte> destination, FastCgiRecord type, int length)
    {
        destination[0] = 1;
        destination[1] = (byte)type;
        destination[2] = 0;
        destination[3] = 1; // the only request on the connection
        BinaryPrimitives.WriteUInt16BigEndian(destination[4..], checked((ushort)length));
        destination[6] = 0;
        destination[7] = 0;
    }
}
