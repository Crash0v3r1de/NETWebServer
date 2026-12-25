using System.Buffers;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Core;

namespace NETWebServer.Http;

/// <summary>What happens to parts of the decoded path when they are put into a URL again.</summary>
public enum UriEscaping
{
    None,

    /// <summary>For the path of a URL.</summary>
    Path,

    /// <summary>For a query.</summary>
    Query,
}

/// <summary>Text with variables in it, split into its parts once when the configuration loads.</summary>
public sealed class ValueTemplate
{
    private readonly Part[] _parts;
    private readonly byte[]? _constant;
    private readonly string[] _names;

    private ValueTemplate(List<Part> parts, params string[] names)
    {
        _names = names;
        _parts = [.. parts];
        if (parts.TrueForAll(p => p.Getter is null))
        {
            _constant = [.. parts.SelectMany(p => p.Text!)];
        }
    }

    /// <summary>The variables in it, in lower case.</summary>
    internal IReadOnlyList<string> VariableNames => _names;

    public bool IsConstant => _constant is not null;

    /// <summary>The value of a template without variables.</summary>
    public ReadOnlyMemory<byte> Constant => _constant ?? throw new InvalidOperationException("The value contains variables.");

    /// <summary>The text before the first variable.</summary>
    public ReadOnlySpan<byte> Prefix => _constant ?? (_parts.Length > 0 ? _parts[0].Text : null);

    /// <summary>Text that is used as it is, even if it contains a dollar sign.</summary>
    public static ValueTemplate Literal(string text) => new([new Part(Encoding.UTF8.GetBytes(text), null, false)]);

    /// <summary>Compiles one parameter. Reports an error and returns null if it is not valid.</summary>
    public static ValueTemplate? Compile(DirectiveContext context, int arg)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Compile(context.Arg(arg), context, arg);
    }

    /// <summary>Compiles a part of a parameter.</summary>
    public static ValueTemplate? Compile(string text, DirectiveContext context, int arg)
    {
        ArgumentNullException.ThrowIfNull(context);
        HttpVariables variables = HttpVariables.Of(context.Scope);
        ConfigLocation location = context.Directive.Args.Count > arg ? context.Directive.Args[arg].Location : context.Directive.Location;
        ValueTemplate? template = Compile(text, variables, location, out string? error);
        if (template is null)
        {
            context.Error(error!);
        }

        return template;
    }

    public static ValueTemplate? Compile(string text, HttpVariables variables, ConfigLocation location, out string? error)
    {
        ArgumentNullException.ThrowIfNull(variables);
        var parts = new List<Part>();
        var names = new List<string>();
        error = Split(
            text,
            literal => parts.Add(new Part(Encoding.UTF8.GetBytes(literal), null, false)),
            name =>
            {
                VariableGetter getter = variables.Reference(name, location, out bool isPath);
                names.Add(name.ToLowerInvariant());
                parts.Add(new Part(null, getter, isPath));
                return true;
            });
        return error is null ? new ValueTemplate(parts, [.. names]) : null;
    }

    /// <summary>Goes through text with variables. Returns an error message, or null.</summary>
    internal static string? Split(string text, Action<string> literal, Func<string, bool> variable)
    {
        int position = 0;
        while (position < text.Length)
        {
            int dollar = text.IndexOf('$', position);
            if (dollar != position)
            {
                string found = dollar < 0 ? text[position..] : text[position..dollar];
                literal(found);
                position += found.Length;
                continue;
            }

            bool braces = position + 1 < text.Length && text[position + 1] == '{';
            int start = position + (braces ? 2 : 1);
            int end = start;
            if (end < text.Length && char.IsAsciiDigit(text[end]))
            {
                // A group number has one digit: "$10" is group 1 and a zero.
                end++;
            }
            else
            {
                while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] == '_'))
                {
                    end++;
                }
            }

            string name = text[start..end];
            if (name.Length == 0 || name == "0" || (braces && (end == text.Length || text[end] != '}')))
            {
                return "a \"$\" is not followed by a variable name";
            }

            if (!variable(name))
            {
                return $"unknown variable \"${name}\"";
            }

            position = end + (braces ? 1 : 0);
        }

        return null;
    }

    /// <summary>Works out the value. The memory stays valid until the request ends.</summary>
    /// <exception cref="HttpFailure">The value is too long. It is never cut off.</exception>
    public ReadOnlyMemory<byte> Evaluate(HttpExchange exchange, UriEscaping escaping = UriEscaping.None)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        return _constant ?? exchange.Store(this, escaping);
    }

    /// <summary>Writes the value. The caller must check <see cref="ByteWriter.Truncated"/>.</summary>
    public void Write(HttpExchange exchange, ref ByteWriter writer, UriEscaping escaping = UriEscaping.None)
    {
        foreach (Part part in _parts)
        {
            if (part.Getter is null)
            {
                writer.Append(part.Text);
            }
            else if (!part.IsPath || escaping == UriEscaping.None)
            {
                part.Getter(exchange, ref writer);
            }
            else
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(HttpExchange.MaxStoredBytes);
                try
                {
                    var raw = new ByteWriter(buffer);
                    part.Getter(exchange, ref raw);
                    UriText.Escape(ref writer, raw.Written, escaping);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
    }

    private readonly record struct Part(byte[]? Text, VariableGetter? Getter, bool IsPath);
}

/// <summary>Escapes bytes for use in a URL.</summary>
public static class UriText
{
    private static readonly SearchValues<byte> PathBytes = SearchValues.Create(
        "-._~!$&'()*+,;=:@/0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"u8);

    // Without the characters that separate or change query arguments.
    private static readonly SearchValues<byte> QueryBytes = SearchValues.Create(
        "-._~!$'()*,;:@/0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"u8);

    public static void Escape(ref ByteWriter writer, scoped ReadOnlySpan<byte> value, UriEscaping escaping)
    {
        SearchValues<byte> allowed = escaping == UriEscaping.Query ? QueryBytes : PathBytes;
        while (!value.IsEmpty)
        {
            int special = value.IndexOfAnyExcept(allowed);
            if (special < 0)
            {
                writer.Append(value);
                return;
            }

            writer.Append(value[..special]);
            writer.Append((byte)'%');
            writer.AppendFormatted(value[special], "X2");
            value = value[(special + 1)..];
        }
    }
}
