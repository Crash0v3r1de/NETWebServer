using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http.Rewrite;

internal sealed class BreakStep : IRewriteStep
{
    public StepResult Run(HttpExchange exchange, ref RewriteState state)
    {
        // As in nginx, a path that changed before "break" stays in this location.
        state.Changed = false;
        return StepResult.Stop;
    }
}

internal sealed class SetStep(int? variable, ValueTemplate value) : IRewriteStep
{
    public static SetStep? Parse(DirectiveContext context)
    {
        string? name = HttpVariables.NameIn(context, 0);
        ValueTemplate? value = ValueTemplate.Compile(context, 1);
        if (name is null || value is null)
        {
            return null;
        }

        if (string.Equals(name, "args", StringComparison.OrdinalIgnoreCase))
        {
            return new SetStep(null, value);
        }

        if (HttpVariables.Of(context.Scope).Declare(name) is not { } variable)
        {
            context.Error(0, $"variable \"${name}\" is set by the server or by another directive and cannot be changed");
            return null;
        }

        return new SetStep(variable, value);
    }

    public StepResult Run(HttpExchange exchange, ref RewriteState state)
    {
        if (variable is { } index)
        {
            exchange.SetVariable(index, value.Evaluate(exchange).Span);
        }
        else
        {
            exchange.SetQuery(value.Evaluate(exchange, UriEscaping.Query));
        }

        return StepResult.Next;
    }
}

internal sealed class IfStep(Condition condition, List<IRewriteStep> steps) : IRewriteStep
{
    public StepResult Run(HttpExchange exchange, ref RewriteState state)
    {
        if (condition.IsTrue(exchange))
        {
            foreach (IRewriteStep step in steps)
            {
                StepResult result = step.Run(exchange, ref state);
                if (result != StepResult.Next)
                {
                    return result;
                }
            }
        }

        return StepResult.Next;
    }
}

/// <summary><c>return code [text]</c>, <c>return code url</c> or <c>return url</c>.</summary>
internal sealed class ReturnStep(int status, ValueTemplate? text) : IRewriteStep
{
    private const int CloseWithoutAnswer = 444;

    public static ReturnStep? Parse(DirectiveContext context)
    {
        string last = context.Arg(context.ArgCount - 1);
        bool onlyUrl = context.ArgCount == 1
            && (last.StartsWith("http://", StringComparison.Ordinal) || last.StartsWith("https://", StringComparison.Ordinal) || last.StartsWith("$scheme", StringComparison.Ordinal));
        int status = onlyUrl ? 302 : (int)context.Number(0, 200, 599);
        if (context.ArgCount == 1 && !onlyUrl)
        {
            if (IsRedirect(status))
            {
                context.Error($"status {status} needs an address");
                return null;
            }

            return new ReturnStep(status, null);
        }

        ValueTemplate? text = ValueTemplate.Compile(context, context.ArgCount - 1);
        if (text is { IsConstant: true } && IsRedirect(status) && !HttpSyntax.IsFieldValue(text.Constant.Span))
        {
            context.Error(context.ArgCount - 1, "the redirect address contains characters that are not allowed");
            return null;
        }

        return text is null ? null : new ReturnStep(status, text);
    }

    public StepResult Run(HttpExchange exchange, ref RewriteState state)
    {
        if (status == CloseWithoutAnswer)
        {
            exchange.Status = status;
            exchange.DropConnection = true;
        }
        else if (text is null)
        {
            ErrorPages.Set(exchange, status);
        }
        else if (IsRedirect(status))
        {
            Redirect(exchange, status, text.Evaluate(exchange, UriEscaping.Path).Span);
        }
        else
        {
            exchange.SetResponse(status, exchange.Location.DefaultType, text.Evaluate(exchange));
        }

        return StepResult.Done;
    }

    internal static void Redirect(HttpExchange exchange, int status, ReadOnlySpan<byte> address)
    {
        if (address.IsEmpty || !HttpSyntax.IsFieldValue(address))
        {
            throw new HttpFailure(500, "the address of a redirect is empty or contains characters that are not allowed");
        }

        ErrorPages.Set(exchange, status);
        exchange.AddHeader("Location"u8, address);
    }

    private static bool IsRedirect(int status) => status is 301 or 302 or 303 or 307 or 308;
}

/// <summary><c>rewrite regex replacement [last|break|redirect|permanent]</c>.</summary>
internal sealed class RewriteStep : IRewriteStep
{
    private readonly ByteRegex _regex;
    private readonly int[] _slots;
    private readonly ValueTemplate _path;
    private readonly ValueTemplate? _query;
    private readonly bool _keepQuery;
    private readonly StepResult _result;
    private readonly bool _stay;
    private readonly int _redirect;

    private RewriteStep(
        ByteRegex regex, int[] slots, ValueTemplate path, ValueTemplate? query, bool keepQuery, StepResult result, bool stay, int redirect)
    {
        _regex = regex;
        _slots = slots;
        _path = path;
        _query = query;
        _keepQuery = keepQuery;
        _result = result;
        _stay = stay;
        _redirect = redirect;
    }

    public static RewriteStep? Parse(DirectiveContext context)
    {
        ByteRegex? regex = ByteRegex.Create(context.Arg(0), ignoreCase: false, out string? error);
        if (regex is null)
        {
            context.Error(0, error!);
            return null;
        }

        HttpCoreSettings.WarnIfSlow(context, regex);
        int[] slots = HttpVariables.Of(context.Scope).DeclareGroups(regex, context.Error);
        string flag = context.ArgCount == 3 ? context.Arg(2) : "";
        string replacement = context.Arg(1);
        bool isUrl = replacement.StartsWith("http://", StringComparison.Ordinal)
            || replacement.StartsWith("https://", StringComparison.Ordinal)
            || replacement.StartsWith("$scheme", StringComparison.Ordinal);
        int redirect = flag switch
        {
            "permanent" => 301,
            "redirect" => 302,
            "" or "last" or "break" => isUrl ? 302 : 0,
            _ => -1,
        };
        if (redirect < 0)
        {
            context.Error(2, $"unknown \"rewrite\" parameter \"{flag}\"");
            return null;
        }

        // A question mark at the end means that the old query is not added.
        bool keepQuery = !replacement.EndsWith('?');
        replacement = keepQuery ? replacement : replacement[..^1];

        // Only a question mark that is written here starts a query, never one inside a value.
        int mark = replacement.IndexOf('?', StringComparison.Ordinal);
        ValueTemplate? path = ValueTemplate.Compile(mark < 0 ? replacement : replacement[..mark], context, 1);
        ValueTemplate? query = mark < 0 ? null : ValueTemplate.Compile(replacement[(mark + 1)..], context, 1);
        if (path is null || (mark >= 0 && query is null))
        {
            return null;
        }

        if (path is { IsConstant: true, Constant.IsEmpty: true })
        {
            context.Error(1, "the new address is empty");
            return null;
        }

        return new RewriteStep(
            regex, slots, path, query, keepQuery, flag is "last" or "break" || redirect != 0 ? StepResult.Stop : StepResult.Next, flag == "break", redirect);
    }

    public StepResult Run(HttpExchange exchange, ref RewriteState state)
    {
        if (!_regex.Match(exchange, exchange.Path, _slots))
        {
            return StepResult.Next;
        }

        ReadOnlyMemory<byte> path = _path.Evaluate(exchange, _redirect == 0 ? UriEscaping.None : UriEscaping.Path);
        ReadOnlyMemory<byte> query = Query(exchange);
        if (_redirect != 0)
        {
            ReadOnlyMemory<byte> address = path;
            if (!query.IsEmpty)
            {
                byte[] all = [.. path.Span, (byte)'?', .. query.Span];
                address = all;
            }

            ReturnStep.Redirect(exchange, _redirect, address.Span);
            return StepResult.Done;
        }

        if (path.IsEmpty || path.Span[0] != '/')
        {
            throw new HttpFailure(500, "a rewritten path does not start with a slash");
        }

        exchange.Rewrite(path.Span, query);
        state.Changed = !_stay;
        return _result;
    }

    private ReadOnlyMemory<byte> Query(HttpExchange exchange)
    {
        ReadOnlyMemory<byte> own = _query?.Evaluate(exchange, UriEscaping.Query) ?? default;
        if (!_keepQuery)
        {
            return own;
        }

        ReadOnlyMemory<byte> old = exchange.KeepQuery();
        return own.IsEmpty ? old : old.IsEmpty ? own : (byte[])[.. own.Span, (byte)'&', .. old.Span];
    }
}

/// <summary>The test in <c>if (…)</c>.</summary>
internal sealed class Condition
{
    private enum Test
    {
        IsSet,
        Equals,
        Matches,
        File,
        Directory,
        Exists,
    }

    private readonly Test _test;
    private readonly bool _negate;
    private readonly ValueTemplate _left;
    private readonly ValueTemplate? _right;
    private readonly ByteRegex? _regex;
    private readonly int[] _slots;

    private Condition(Test test, bool negate, ValueTemplate left, ValueTemplate? right = null, ByteRegex? regex = null, int[]? slots = null)
    {
        _test = test;
        _negate = negate;
        _left = left;
        _right = right;
        _regex = regex;
        _slots = slots ?? [];
    }

    public static Condition? Parse(DirectiveContext context)
    {
        // The brackets are part of the first and last word, or words of their own.
        List<string> words = [.. context.Directive.Args.Select(a => a.Value)];
        if (!words[0].StartsWith('(') || !words[^1].EndsWith(')') || string.Concat(words).Length < 3)
        {
            context.Error("the condition of \"if\" must be in brackets");
            return null;
        }

        words[0] = words[0][1..];
        words[^1] = words[^1][..^1];
        if (words[0].Length == 0)
        {
            words.RemoveAt(0);
        }

        if (words[^1].Length == 0 && words.Count != 3)
        {
            words.RemoveAt(words.Count - 1);
        }

        switch (words)
        {
            case [['$', _, ..] value]:
                return Template(context, value) is { } tested ? new Condition(Test.IsSet, false, tested) : null;

            case [var option, var path] when Kind(option) is { } kind:
                return Template(context, path) is { } file ? new Condition(kind, option[0] == '!', file) : null;

            case [var value, "=" or "!=", var other]:
                return Template(context, value) is { } left && Template(context, other) is { } right
                    ? new Condition(Test.Equals, words[1][0] == '!', left, right)
                    : null;

            case [var value, "~" or "~*" or "!~" or "!~*", var pattern]:
                ByteRegex? regex = ByteRegex.Create(pattern, words[1].EndsWith('*'), out string? error);
                if (regex is null)
                {
                    context.Error(error!);
                    return null;
                }

                HttpCoreSettings.WarnIfSlow(context, regex);
                int[] slots = HttpVariables.Of(context.Scope).DeclareGroups(regex, context.Error);
                return Template(context, value) is { } subject ? new Condition(Test.Matches, words[1][0] == '!', subject, null, regex, slots) : null;

            default:
                context.Error("the condition of \"if\" is not understood");
                return null;
        }
    }

    public bool IsTrue(HttpExchange exchange)
    {
        ReadOnlySpan<byte> left = _left.Evaluate(exchange).Span;
        bool result = _test switch
        {
            Test.IsSet => !left.IsEmpty && !left.SequenceEqual("0"u8),
            Test.Equals => left.SequenceEqual(_right!.Evaluate(exchange).Span),
            Test.Matches => _regex!.Match(exchange, left, _slots),
            _ => IsOnDisk(Encoding.UTF8.GetString(left)),
        };
        return result != _negate;
    }

    private static ValueTemplate? Template(DirectiveContext context, string text) => ValueTemplate.Compile(text, context, 0);

    private static Test? Kind(string option) => option.TrimStart('!') switch
    {
        "-f" => Test.File,
        "-d" => Test.Directory,
        "-e" => Test.Exists,
        _ => null,
    };

    private bool IsOnDisk(string path) => _test switch
    {
        Test.File => File.Exists(path),
        Test.Directory => Directory.Exists(path),
        _ => Path.Exists(path),
    };
}
