using NETWebServer.Core;

namespace NETWebServer.Http;

/// <summary>The time as access logs write it, formatted at most once per second.</summary>
internal sealed class LocalClock
{
    private volatile Entry _current = new(-1, []);

    public ReadOnlySpan<byte> Bytes
    {
        get
        {
            long second = DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond;
            Entry current = _current;
            if (current.Second != second)
            {
                // Two threads may both do this. The results are equal, so either may stay.
                _current = current = new Entry(second, Format(new DateTimeOffset(second * TimeSpan.TicksPerSecond, TimeSpan.Zero).ToLocalTime()));
            }

            return current.Bytes;
        }
    }

    private static byte[] Format(DateTimeOffset now)
    {
        var writer = new ByteWriter(stackalloc byte[32]);
        writer.AppendFormatted(now, "dd/MMM/yyyy:HH:mm:ss ");
        int offset = (int)now.Offset.TotalMinutes;
        writer.Append(offset < 0 ? (byte)'-' : (byte)'+');
        writer.AppendPadded(Math.Abs(offset) / 60, 2);
        writer.AppendPadded(Math.Abs(offset) % 60, 2);
        return writer.Written.ToArray();
    }

    private sealed record Entry(long Second, byte[] Bytes);
}
