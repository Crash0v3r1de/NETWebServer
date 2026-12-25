using System.Buffers.Text;

namespace NETWebServer.Core;

/// <summary>
/// Writes text as bytes into a fixed span. When the span is full the rest is left out and
/// <see cref="Truncated"/> is set, so formatting can never overrun or allocate.
/// </summary>
public ref struct ByteWriter(Span<byte> destination)
{
    private readonly Span<byte> _destination = destination;

    public int Length { get; private set; }

    public bool Truncated { get; private set; }

    public readonly ReadOnlySpan<byte> Written => _destination[..Length];

    /// <summary>Takes back what was written after this length.</summary>
    public void Rewind(int length)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)length, (uint)Length);
        Length = length;
    }

    public void Append(scoped ReadOnlySpan<byte> bytes)
    {
        Span<byte> free = _destination[Length..];
        if (bytes.Length > free.Length)
        {
            bytes = bytes[..free.Length];
            Truncated = true;
        }

        bytes.CopyTo(free);
        Length += bytes.Length;
    }

    public void Append(byte value)
    {
        if (Length == _destination.Length)
        {
            Truncated = true;
            return;
        }

        _destination[Length++] = value;
    }

    /// <summary>Takes the next bytes for the caller to fill. Returns false if there are not enough.</summary>
    public bool TryReserve(int length, out Span<byte> reserved)
    {
        if (length > _destination.Length - Length)
        {
            Truncated = true;
            reserved = default;
            return false;
        }

        reserved = _destination.Slice(Length, length);
        Length += length;
        return true;
    }

    /// <summary>Appends text as UTF-8.</summary>
    public void Append(scoped ReadOnlySpan<char> text)
    {
        System.Buffers.OperationStatus status = System.Text.Unicode.Utf8.FromUtf16(
            text, _destination[Length..], out _, out int written);
        Truncated |= status != System.Buffers.OperationStatus.Done;
        Length += written;
    }

    public void Append(long value)
    {
        if (Utf8Formatter.TryFormat(value, _destination[Length..], out int written))
        {
            Length += written;
        }
        else
        {
            Truncated = true;
        }
    }

    /// <summary>Appends milliseconds as seconds with three decimals, for example 1.042.</summary>
    public void AppendSeconds(long milliseconds)
    {
        milliseconds = Math.Max(milliseconds, 0);
        Append(milliseconds / 1000);
        Append((byte)'.');
        AppendPadded((int)(milliseconds % 1000), 3);
    }

    public void AppendPadded(int value, int digits)
    {
        Span<byte> buffer = stackalloc byte[10];
        for (int i = digits - 1; i >= 0; i--)
        {
            buffer[i] = (byte)('0' + value % 10);
            value /= 10;
        }

        Append(buffer[..digits]);
    }

    public void AppendFormatted<T>(T value, ReadOnlySpan<char> format = default)
        where T : IUtf8SpanFormattable
    {
        if (value.TryFormat(_destination[Length..], out int written, format, null))
        {
            Length += written;
        }
        else
        {
            Truncated = true;
        }
    }
}
