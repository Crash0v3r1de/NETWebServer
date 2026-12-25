using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Logging;

namespace NETWebServer.StreamProxy;

/// <summary>Text with variables in it, split into its parts once when the configuration loads.</summary>
internal sealed class StreamTemplate
{
    /// <summary>The longest value that is used for anything but logs.</summary>
    public const int MaxBytes = 1024;

    private readonly List<(byte[]? Text, StreamGetter? Getter)> _parts = [];
    private readonly List<string> _names = [];

    private StreamTemplate()
    {
    }

    /// <summary>The variables in it.</summary>
    public IReadOnlyList<string> Names => _names;

    /// <summary>Compiles one parameter. Reports an error and returns null if it is not valid.</summary>
    public static StreamTemplate? Compile(DirectiveContext c, int arg)
    {
        StreamTemplate? template = Compile(c.Arg(arg), StreamVariables.Of(c.Scope), c.Directive.Args[arg].Location, out string? error);
        if (template is null)
        {
            c.Error(arg, error!);
        }

        return template;
    }

    public static StreamTemplate? Compile(string text, StreamVariables variables, ConfigLocation location, out string? error)
    {
        var template = new StreamTemplate();
        error = ValueTemplate.Split(
            text,
            literal => template._parts.Add((Encoding.UTF8.GetBytes(literal), null)),
            name =>
            {
                template._names.Add(name);
                template._parts.Add((null, variables.Reference(name, location)));
                return true;
            });
        return error is null ? template : null;
    }

    public void Write(StreamSession session, ref ByteWriter writer)
    {
        foreach ((byte[]? text, StreamGetter? getter) in _parts)
        {
            if (getter is null)
            {
                writer.Append(text);
            }
            else
            {
                getter(session, ref writer);
            }
        }
    }

    /// <summary>Works out the value. Returns null if it is too long, because part of a name or key is another one.</summary>
    public byte[]? Evaluate(StreamSession session)
    {
        Span<byte> buffer = stackalloc byte[MaxBytes];
        var writer = new ByteWriter(buffer);
        Write(session, ref writer);
        return writer.Truncated ? null : writer.Written.ToArray();
    }

    /// <summary>Whether every value has room in a log entry.</summary>
    public bool FitsLog => MaxLogValue >= 64;

    private int MaxLogValue =>
        Math.Min(LogFormat.MaxValueBytes, (LogChannel.MaxEntryBytes - 1 - _parts.Sum(p => p.Text?.Length ?? 0)) / Math.Max(_names.Count, 1));

    /// <summary>Writes a log entry, with values escaped so that no client can forge one.</summary>
    public void WriteLog(StreamSession session, LogEscaping escaping, ref ByteWriter writer)
    {
        int max = MaxLogValue;
        Span<byte> scratch = stackalloc byte[LogFormat.MaxValueBytes];
        foreach ((byte[]? text, StreamGetter? getter) in _parts)
        {
            if (getter is null)
            {
                writer.Append(text);
                continue;
            }

            var value = new ByteWriter(scratch);
            getter(session, ref value);
            if (escaping == LogEscaping.Json)
            {
                LogEscape.Json(ref writer, value.Written, max);
            }
            else if (value.Length == 0)
            {
                writer.Append((byte)'-');
            }
            else
            {
                LogEscape.Text(ref writer, value.Written, max);
            }
        }
    }
}

/// <summary>One <c>access_log</c> of a <c>stream</c> block.</summary>
internal sealed class StreamLog(StreamTemplate format, LogEscaping escaping, StreamTemplate? condition, LogChannel channel)
{
    public void Write(StreamSession session)
    {
        if (condition is not null && condition.Evaluate(session) is [] or [(byte)'0'])
        {
            return;
        }

        byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(LogChannel.MaxEntryBytes);
        Span<byte> entry = buffer.AsSpan(0, LogChannel.MaxEntryBytes);
        var writer = new ByteWriter(entry[..^1]);
        format.WriteLog(session, escaping, ref writer);
        int length = writer.Length;
        entry[length++] = (byte)'\n';
        channel.Write(entry[..length]);
        System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
    }
}
