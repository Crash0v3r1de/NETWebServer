using NETWebServer.Core;

namespace NETWebServer.Protocols.Http2;

/// <summary>Received body bytes that nobody has read yet. The owner makes sure that only one thread uses it at a time.</summary>
public sealed class ReceivedData
{
    private readonly Queue<BufferLease> _segments = new();
    private BufferLease _last;
    private int _start;
    private int _end;

    public int Length { get; private set; }

    /// <summary>Returns false if no memory is left.</summary>
    public bool TryAdd(BufferPool buffers, ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            if (_end == _last.Length)
            {
                // Tiny frames share a buffer, so they cannot use more memory than they bring data.
                if (!buffers.TryRent(data.Length + Length <= BufferPool.SmallBytes ? BufferSize.Small : BufferSize.Medium, out BufferLease lease))
                {
                    return false;
                }

                _segments.Enqueue(lease);
                _last = lease;
                _end = 0;
            }

            int count = Math.Min(data.Length, _last.Length - _end);
            data[..count].CopyTo(_last.Span[_end..]);
            data = data[count..];
            _end += count;
            Length += count;
        }

        return true;
    }

    public int Read(Span<byte> destination)
    {
        int total = 0;
        while (Length > 0 && !destination.IsEmpty)
        {
            BufferLease first = _segments.Peek();
            int end = _segments.Count == 1 ? _end : first.Length;
            int count = Math.Min(end - _start, destination.Length);
            first.Span.Slice(_start, count).CopyTo(destination);
            destination = destination[count..];
            _start += count;
            total += count;
            Length -= count;
            if (_start == end)
            {
                _ = _segments.Dequeue();
                first.Return();
                _start = 0;
                if (_segments.Count == 0)
                {
                    _last = default;
                    _end = 0;
                }
            }
        }

        return total;
    }

    public void Clear()
    {
        while (_segments.TryDequeue(out BufferLease lease))
        {
            lease.Return();
        }

        _last = default;
        _start = 0;
        _end = 0;
        Length = 0;
    }
}
