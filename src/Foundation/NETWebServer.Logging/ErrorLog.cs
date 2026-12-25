using System.Text;
using NETWebServer.Core;

namespace NETWebServer.Logging;

/// <summary>
/// The error log. Lines look like nginx's, with the event number added:
/// <c>2026/12/23 21:04:05 [error] 4711: E2002 message</c>.
/// </summary>
public sealed class ErrorLog
{
    /// <summary>Lines per event and second before repeats are counted instead of written.</summary>
    public const int BurstPerSecond = 20;

    private readonly Lock _repeatLock = new();
    private readonly Dictionary<LogEvent, Repeat> _repeats = [];
    private readonly TimeProvider _time;
    private readonly Action<string>? _fallback;
    private volatile Target _target;

    public ErrorLog(LogChannel? channel, LogLevel level, TimeProvider? time = null, Action<string>? fallback = null)
    {
        _target = new Target(channel is null ? [] : [(channel, level)], level);
        _time = time ?? TimeProvider.System;
        _fallback = fallback;
    }

    public bool IsEnabled(LogLevel level) => level <= _target.Level;

    /// <summary>Switches to other logs, for example after a reload. Each gets what is at least as serious as its level.</summary>
    public void Redirect(IReadOnlyList<(LogChannel Channel, LogLevel Level)> channels) =>
        _target = new Target([.. channels], channels.Max(c => c.Level));

    public void Write(LogLevel level, LogEvent id, string message)
    {
        if (IsEnabled(level) && !IsRepeat(level, id))
        {
            Emit(level, id, message);
        }
    }

    public void Write(LogLevel level, LogEvent id, string message, Exception error)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (IsEnabled(level) && !IsRepeat(level, id))
        {
            // The full trace only for faults in the server itself, where it is needed to fix them.
            string detail = level <= LogLevel.Critical ? error.ToString() : $"{error.GetType().Name}: {error.Message}";
            Emit(level, id, $"{message}: {detail}");
        }
    }

    /// <summary>Reports how many repeats were left out. The server calls this once per second.</summary>
    public void ReportSuppressed()
    {
        List<(LogEvent Id, LogLevel Level, int Count)>? report = null;
        lock (_repeatLock)
        {
            foreach ((LogEvent id, Repeat repeat) in _repeats)
            {
                if (repeat.Suppressed > 0 && _time.GetElapsedTime(repeat.WindowStart) >= TimeSpan.FromSeconds(1))
                {
                    (report ??= []).Add((id, repeat.Level, repeat.Suppressed));
                    repeat.Suppressed = 0;
                    repeat.Count = 0;
                }
            }
        }

        foreach ((LogEvent id, LogLevel level, int count) in report ?? [])
        {
            Emit(level, LogEvent.MessagesSuppressed, $"{count} more messages like E{(int)id} were left out");
        }
    }

    private bool IsRepeat(LogLevel level, LogEvent id)
    {
        if (id == LogEvent.None)
        {
            return false;
        }

        lock (_repeatLock)
        {
            // The table has one row per event number, which is a fixed set, so it cannot grow.
            if (!_repeats.TryGetValue(id, out Repeat? repeat))
            {
                _repeats.Add(id, repeat = new Repeat { WindowStart = _time.GetTimestamp() });
            }

            if (repeat.Suppressed == 0 && _time.GetElapsedTime(repeat.WindowStart) >= TimeSpan.FromSeconds(1))
            {
                repeat.WindowStart = _time.GetTimestamp();
                repeat.Count = 0;
            }

            if (++repeat.Count <= BurstPerSecond)
            {
                return false;
            }

            repeat.Suppressed++;
            repeat.Level = level;
            return true;
        }
    }

    private void Emit(LogLevel level, LogEvent id, string message)
    {
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(LogChannel.MaxEntryBytes);
        try
        {
            // One byte is kept back so that even a cut-off entry ends its line.
            var writer = new ByteWriter(buffer.AsSpan(0, LogChannel.MaxEntryBytes - 1));
            writer.AppendFormatted(_time.GetLocalNow(), "yyyy/MM/dd HH:mm:ss");
            writer.Append(" ["u8);
            writer.Append(LogLevels.NameOf(level));
            writer.Append("] "u8);
            writer.Append(Environment.ProcessId);
            writer.Append(": "u8);
            if (id != LogEvent.None)
            {
                writer.Append((byte)'E');
                writer.Append((int)id);
                writer.Append((byte)' ');
            }

            AppendPrintable(ref writer, message);
            int length = writer.Length;
            buffer[length++] = (byte)'\n';
            bool isWritten = false;
            foreach ((LogChannel channel, LogLevel most) in _target.Channels)
            {
                isWritten |= level <= most && channel.Write(buffer.AsSpan(0, length));
            }

            if (!isWritten && level <= LogLevel.Error)
            {
                _fallback?.Invoke(Encoding.UTF8.GetString(buffer, 0, length));
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Messages may quote file names or client text, so control characters never pass through.</summary>
    private static void AppendPrintable(ref ByteWriter writer, string message)
    {
        ReadOnlySpan<char> rest = message;
        while (!rest.IsEmpty)
        {
            int control = 0;
            while (control < rest.Length && !IsUnsafe(rest[control]))
            {
                control++;
            }

            writer.Append(rest[..control]);
            if (control == rest.Length)
            {
                return;
            }

            writer.Append("\\u"u8);
            writer.AppendFormatted((int)rest[control], "X4");
            rest = rest[(control + 1)..];
        }
    }

    // Line and paragraph separators, and characters that change text direction, can also mislead a reader.
    private static bool IsUnsafe(char c) =>
        char.IsControl(c) || c is '\u2028' or '\u2029' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069');

    private sealed record Target((LogChannel Channel, LogLevel Level)[] Channels, LogLevel Level);

    private sealed class Repeat
    {
        public long WindowStart;
        public int Count;
        public int Suppressed;
        public LogLevel Level;
    }
}
