using NETWebServer.Configuration;
using NETWebServer.Logging;

namespace NETWebServer.Http;

/// <summary>Where an <c>access_log</c> goes.</summary>
/// <param name="Path">A complete path, or a <see cref="SyslogAddress"/>.</param>
/// <param name="Format">The name of the format, or null.</param>
/// <param name="Overflow">What happens when the disk is too slow.</param>
/// <param name="Condition">The text after <c>if=</c>, or null.</param>
internal sealed record LogTarget(string Path, string? Format, LogOverflow Overflow, string? Condition);

/// <summary>Reads <c>log_format</c> and <c>access_log</c>, which HTTP and TCP have in common.</summary>
internal static class LogDirectives
{
    /// <summary>Returns the text of a <c>log_format</c>, or null after an error.</summary>
    public static string? ReadFormat(DirectiveContext c, out LogEscaping escaping)
    {
        int first = 1;
        escaping = LogEscaping.Text;
        if (c.Arg(1).StartsWith("escape=", StringComparison.Ordinal))
        {
            first = 2;
            switch (c.Arg(1))
            {
                case "escape=default":
                    break;
                case "escape=json":
                    escaping = LogEscaping.Json;
                    break;
                default:
                    // "escape=none" exists in nginx, but lets clients forge log entries.
                    c.Error(1, "\"escape\" must be \"default\" or \"json\"");
                    return null;
            }
        }

        if (c.ArgCount == first)
        {
            c.Error("the format is missing");
            return null;
        }

        return string.Concat(c.Directive.Args.Skip(first).Select(a => a.Value));
    }

    /// <summary>Handles <c>access_log off</c>. Returns whether there is nothing more to do for the line.</summary>
    /// <param name="c">The line.</param>
    /// <param name="hasOthers">Whether the block has other logs already.</param>
    /// <param name="isOff">Whether the block has said "off", which this line may do.</param>
    public static bool IsOff(DirectiveContext c, bool hasOthers, ref bool isOff)
    {
        if (c.Arg(0) == "off")
        {
            if (c.ArgCount > 1 || hasOthers)
            {
                c.Error("\"access_log off\" cannot be combined with other logs or parameters");
            }

            isOff = true;
        }
        else if (isOff)
        {
            c.Error("the access log is already off here");
        }

        return isOff;
    }

    /// <summary>Reads the other forms of <c>access_log</c>. Returns null after an error.</summary>
    public static LogTarget? ReadTarget(DirectiveContext c)
    {
        string? format = null;
        LogOverflow overflow = LogOverflow.Drop;
        string? condition = null;
        for (int i = 1; i < c.ArgCount; i++)
        {
            switch (c.Arg(i))
            {
                case var test when test.StartsWith("if=", StringComparison.Ordinal):
                    condition = test[3..];
                    break;
                case "overflow=drop":
                    break;
                case "overflow=wait":
                    overflow = LogOverflow.Wait;
                    break;
                case var other when i == 1:
                    format = other;
                    break;
                default:
                    c.Error(i, $"invalid \"access_log\" parameter \"{c.Arg(i)}\"");
                    return null;
            }
        }

        string path = c.Arg(0);
        if (!SyslogAddress.IsOne(path))
        {
            path = c.Document.ResolvePath(path);
        }
        else if (SyslogAddress.Parse(path, out string? problem) is null)
        {
            c.Error(0, problem!);
            return null;
        }

        return new LogTarget(path, format, overflow, condition);
    }
}
