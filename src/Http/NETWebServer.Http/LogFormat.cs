using System.Text;
using NETWebServer.Core;
using NETWebServer.Logging;

namespace NETWebServer.Http;

public enum LogEscaping
{
    /// <summary>nginx's <c>escape=default</c>.</summary>
    Text,

    /// <summary>nginx's <c>escape=json</c>.</summary>
    Json,
}

/// <summary>A <c>log_format</c>, split into text and variables when the configuration loads.</summary>
public sealed class LogFormat
{
    /// <summary>nginx's predefined format, used when an <c>access_log</c> names none.</summary>
    public const string Combined =
        "$remote_addr - $remote_user [$time_local] \"$request\" $status $body_bytes_sent \"$http_referer\" \"$http_user_agent\"";

    // Passwords and session tokens do not belong in log files.
    private static readonly HashSet<string> Secret =
        new(["http_authorization", "http_proxy_authorization", "http_cookie", "sent_http_set_cookie"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The most a value may use after escaping. Without a limit, one long header would push the
    /// rest of the entry out and let a client multiply the size of the log.
    /// </summary>
    public const int MaxValueBytes = 4096;

    private readonly Part[] _parts;
    private readonly int _maxValueBytes;
    private readonly LogEscaping _escaping;

    private LogFormat(Part[] parts, LogEscaping escaping)
    {
        _parts = parts;
        _escaping = escaping;
        _maxValueBytes = MaxValue(parts);
    }

    /// <summary>Returns null and an error message if the text names an unknown variable.</summary>
    /// <param name="text">The text of the format.</param>
    /// <param name="escaping">How values are escaped.</param>
    /// <param name="error">Receives the error message.</param>
    /// <param name="find">Finds variables, or null for the built-in ones only.</param>
    public static LogFormat? Compile(string text, LogEscaping escaping, out string? error, Func<string, VariableGetter?>? find = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        find ??= Variables.Find;
        var parts = new List<Part>();
        error = ValueTemplate.Split(
            text,
            literal => parts.Add(new Part(Encoding.UTF8.GetBytes(literal), null)),
            name =>
            {
                VariableGetter? getter = IsSecret(name) ? Redacted(name.ToLowerInvariant()) : find(name);
                parts.Add(new Part(null, getter));
                return getter is not null;
            });
        if (error is not null)
        {
            return null;
        }

        if (MaxValue(parts) < 64)
        {
            error = "the log format is too long";
            return null;
        }

        return new LogFormat([.. parts], escaping);
    }

    /// <summary>Shares the entry between the values, so that every field always fits.</summary>
    private static int MaxValue(IReadOnlyCollection<Part> parts)
    {
        int free = LogChannel.MaxEntryBytes - 1 - parts.Sum(p => p.Text?.Length ?? 0);
        return Math.Min(MaxValueBytes, free / Math.Max(parts.Count(p => p.Getter is not null), 1));
    }

    /// <summary>Formats one entry, without its line break.</summary>
    /// <param name="exchange">The finished request.</param>
    /// <param name="writer">Where the entry goes.</param>
    /// <param name="scratch">Working space for one unescaped value.</param>
    /// <returns>
    /// False if a value could not be read from this request's own data. The entry then says
    /// <c>[invalid]</c> in its place, and the other fields are still true.
    /// </returns>
    public bool Write(HttpExchange exchange, ref ByteWriter writer, Span<byte> scratch)
    {
        bool valid = true;
        foreach (Part part in _parts)
        {
            if (part.Getter is null)
            {
                writer.Append(part.Text);
                continue;
            }

            var value = new ByteWriter(scratch);
            bool found;
            try
            {
                found = part.Getter(exchange, ref value);
            }
            catch (HttpFailure)
            {
                // The value is this request's own, but it could not be worked out, for example because it is too long.
                writer.Append("[failed]"u8);
                continue;
            }
            catch (Exception)
            {
                // Above all a buffer that this request no longer owns. Nothing that was read is kept.
                valid = false;
                writer.Append("[invalid]"u8);
                continue;
            }

            if (_escaping == LogEscaping.Json)
            {
                LogEscape.Json(ref writer, value.Written, _maxValueBytes);
            }
            else if (!found || value.Length == 0)
            {
                writer.Append((byte)'-');
            }
            else
            {
                LogEscape.Text(ref writer, value.Written, _maxValueBytes);
            }
        }

        return valid;
    }

    // A single cookie is as secret as all of them.
    private static bool IsSecret(string name) => Secret.Contains(name) || name.StartsWith("cookie_", StringComparison.OrdinalIgnoreCase);

    private static VariableGetter Redacted(string name)
    {
        VariableGetter original = Variables.Find(name)!;
        return (exchange, ref writer) =>
        {
            // Show that the header was there, which is often what matters, but never its value.
            Span<byte> ignored = stackalloc byte[1];
            var probe = new ByteWriter(ignored);
            if (!original(exchange, ref probe))
            {
                return false;
            }

            writer.Append("[redacted]"u8);
            return true;
        };
    }

    private readonly record struct Part(byte[]? Text, VariableGetter? Getter);
}

/// <summary>One <c>access_log</c>: a format and the log it is written to.</summary>
/// <param name="format">What an entry contains.</param>
/// <param name="channel">Where it goes.</param>
/// <param name="condition">Entries are left out when this is empty or "0". Null logs everything.</param>
public sealed class AccessLog(LogFormat format, LogChannel channel, ValueTemplate? condition = null)
{
    /// <summary>Writes the entry. Returns false if part of it could not be read and was marked.</summary>
    public bool Write(HttpExchange exchange)
    {
        if (condition is not null && !IsWanted(exchange))
        {
            return true;
        }

        // Both buffers come from a per-thread cache, so nothing is allocated for each request.
        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(LogChannel.MaxEntryBytes * 2);
        Span<byte> entry = buffer.AsSpan(0, LogChannel.MaxEntryBytes);
        var writer = new ByteWriter(entry[..^1]);
        bool valid = format.Write(exchange, ref writer, buffer.AsSpan(LogChannel.MaxEntryBytes));
        int length = writer.Length;
        entry[length++] = (byte)'\n';
        channel.Write(entry[..length]);
        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        return valid;
    }

    private bool IsWanted(HttpExchange exchange)
    {
        try
        {
            Span<byte> start = stackalloc byte[2];
            var writer = new ByteWriter(start);
            condition!.Write(exchange, ref writer);
            return writer.Length > 0 && !writer.Written.SequenceEqual("0"u8);
        }
        catch (Exception)
        {
            // When in doubt, the entry is written, and marks what could not be read.
            return true;
        }
    }
}
