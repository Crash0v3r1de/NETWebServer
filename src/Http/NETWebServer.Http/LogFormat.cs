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
        new(["http_authorization", "http_proxy_authorization", "http_cookie"], StringComparer.OrdinalIgnoreCase);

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
    public static LogFormat? Compile(string text, LogEscaping escaping, out string? error)
    {
        ArgumentNullException.ThrowIfNull(text);
        error = null;
        var parts = new List<Part>();
        int position = 0;
        while (position < text.Length)
        {
            int dollar = text.IndexOf('$', position);
            if (dollar != position)
            {
                string literal = dollar < 0 ? text[position..] : text[position..dollar];
                parts.Add(new Part(Encoding.UTF8.GetBytes(literal), null));
                position += literal.Length;
                continue;
            }

            bool braces = position + 1 < text.Length && text[position + 1] == '{';
            int start = position + (braces ? 2 : 1);
            int end = start;
            while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] == '_'))
            {
                end++;
            }

            string name = text[start..end];
            if (name.Length == 0 || (braces && (end == text.Length || text[end] != '}')))
            {
                error = "a \"$\" is not followed by a variable name";
                return null;
            }

            VariableGetter? getter = Secret.Contains(name) ? Redacted(name) : Variables.Find(name);
            if (getter is null)
            {
                error = $"unknown variable \"${name}\"";
                return null;
            }

            parts.Add(new Part(null, getter));
            position = end + (braces ? 1 : 0);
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
public sealed class AccessLog(LogFormat format, LogChannel channel)
{
    /// <summary>Writes the entry. Returns false if part of it could not be read and was marked.</summary>
    public bool Write(HttpExchange exchange)
    {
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
}
