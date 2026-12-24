using System.Text;

namespace NETWebServer.Configuration;

/// <summary>
/// Parses nginx configuration syntax. Token rules follow <c>ngx_conf_read_token</c>, so that a
/// file means the same thing to both servers.
/// </summary>
public static class ConfigParser
{
    public const int MaxFileBytes = 16 * 1024 * 1024;
    public const int MaxTokenLength = 16 * 1024;
    public const int MaxDepth = 32;
    public const int MaxArgs = 1024;

    internal static readonly UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    public static ConfigFile ParseFile(string path)
    {
        // Bounded read: the size is checked on the open file, not on its name.
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length > MaxFileBytes)
        {
            throw new ConfigException(new ConfigLocation(path, 1, 1), $"file is larger than {MaxFileBytes} bytes");
        }

        byte[] bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return Parse(path, bytes);
    }

    public static ConfigFile Parse(string path, ReadOnlySpan<byte> bytes)
    {
        bool bom = bytes.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]);
        if (bom)
        {
            bytes = bytes[3..];
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException e)
        {
            int line = 1 + bytes[..Math.Clamp(e.Index, 0, bytes.Length)].Count((byte)'\n');
            throw new ConfigException(new ConfigLocation(path, line, 1), "file is not valid UTF-8");
        }

        return Parse(path, text, bom);
    }

    public static ConfigFile Parse(string path, string text, bool hasByteOrderMark = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lexer = new Lexer(path, text);
        var root = new List<ConfigDirective>();
        var open = new Stack<(ConfigDirective Directive, List<ConfigDirective> Outer)>();
        List<ConfigDirective> current = root;

        while (true)
        {
            Statement statement = lexer.ReadStatement();
            switch (statement.End)
            {
                case StatementEnd.EndOfFile:
                    if (open.Count > 0)
                    {
                        ConfigDirective unclosed = open.Peek().Directive;
                        throw new ConfigException(
                            lexer.Here, $"unexpected end of file, expecting \"}}\" for \"{unclosed.Name}\" opened at line {unclosed.Location.Line}");
                    }

                    return new ConfigFile(path, text, hasByteOrderMark, root);

                case StatementEnd.CloseBrace:
                    if (!open.TryPop(out (ConfigDirective Directive, List<ConfigDirective> Outer) closed))
                    {
                        throw new ConfigException(lexer.LastCharacter, "unexpected \"}\"");
                    }

                    closed.Directive.Block = current;
                    closed.Directive.End = lexer.Position;
                    current = closed.Outer;
                    break;

                default:
                    var directive = new ConfigDirective(statement.Tokens[0], statement.Tokens.GetRange(1, statement.Tokens.Count - 1))
                    {
                        Terminator = lexer.Position - 1,
                        End = lexer.Position,
                    };
                    current.Add(directive);
                    if (statement.End == StatementEnd.OpenBrace)
                    {
                        if (open.Count == MaxDepth)
                        {
                            throw new ConfigException(directive.Location, $"blocks are nested deeper than {MaxDepth} levels");
                        }

                        open.Push((directive, current));
                        current = [];
                    }

                    break;
            }
        }
    }

    private enum StatementEnd
    {
        Semicolon,
        OpenBrace,
        CloseBrace,
        EndOfFile,
    }

    private readonly record struct Statement(StatementEnd End, List<ConfigToken> Tokens);

    private sealed class Lexer(string path, string text)
    {
        private int _line = 1;
        private int _lineStart;

        public int Position { get; private set; }

        public ConfigLocation Here => At(Position);

        public ConfigLocation LastCharacter => At(Position - 1);

        public Statement ReadStatement()
        {
            var tokens = new List<ConfigToken>();
            while (true)
            {
                SkipSpace();
                if (Position == text.Length)
                {
                    if (tokens.Count > 0)
                    {
                        throw new ConfigException(Here, "unexpected end of file, expecting \";\" or \"}\"");
                    }

                    return new Statement(StatementEnd.EndOfFile, tokens);
                }

                char c = text[Position];
                switch (c)
                {
                    case '#':
                        SkipComment();
                        break;
                    case ';' or '{':
                        if (tokens.Count == 0)
                        {
                            throw new ConfigException(Here, $"unexpected \"{c}\"");
                        }

                        Position++;
                        return new Statement(c == ';' ? StatementEnd.Semicolon : StatementEnd.OpenBrace, tokens);
                    case '}':
                        if (tokens.Count > 0)
                        {
                            throw new ConfigException(Here, "unexpected \"}\", a \";\" may be missing");
                        }

                        Position++;
                        return new Statement(StatementEnd.CloseBrace, tokens);
                    default:
                        if (tokens.Count == MaxArgs)
                        {
                            throw new ConfigException(Here, $"more than {MaxArgs} parameters");
                        }

                        tokens.Add(c is '"' or '\'' ? ReadQuoted(c) : ReadPlain());
                        break;
                }
            }
        }

        private ConfigToken ReadPlain()
        {
            int start = Position;
            ConfigLocation location = Here;
            bool afterDollar = false;
            while (Position < text.Length)
            {
                char c = text[Position];
                if (c == '{' && afterDollar)
                {
                    // ${name} belongs to the value; it does not open a block.
                    afterDollar = false;
                    Position++;
                    continue;
                }

                if (IsSpace(c) || c is ';' or '{')
                {
                    break;
                }

                afterDollar = c == '$';
                Advance(location);
                if (c == '\\' && Position < text.Length)
                {
                    Advance(location);
                }
            }

            return new ConfigToken(Unescape(text.AsSpan(start, Position - start)), start, Position, location);
        }

        private ConfigToken ReadQuoted(char quote)
        {
            int start = Position;
            ConfigLocation location = Here;
            Position++;
            while (true)
            {
                if (Position == text.Length)
                {
                    throw new ConfigException(location, $"unexpected end of file, the {quote} opened here is never closed");
                }

                char c = text[Position];
                Advance(location);
                if (c == quote)
                {
                    break;
                }

                if (c == '\\' && Position < text.Length)
                {
                    Advance(location);
                }
            }

            if (Position < text.Length)
            {
                char next = text[Position];
                if (!IsSpace(next) && next is not (';' or '{' or ')'))
                {
                    throw new ConfigException(Here, $"unexpected \"{Printable(next)}\" after a quoted value");
                }
            }

            string value = Unescape(text.AsSpan(start + 1, Position - start - 2));
            return new ConfigToken(value, start, Position, location);
        }

        private void Advance(ConfigLocation tokenStart)
        {
            char c = text[Position];
            if (c == '\0')
            {
                throw new ConfigException(Here, "NUL characters are not allowed");
            }

            Position++;
            if (c == '\n')
            {
                _line++;
                _lineStart = Position;
            }

            // The limit is on the raw text, so the check does not depend on escapes.
            if (++_tokenLength > MaxTokenLength)
            {
                throw new ConfigException(tokenStart, $"value is longer than {MaxTokenLength} characters");
            }
        }

        private int _tokenLength;

        private void SkipSpace()
        {
            _tokenLength = 0;
            while (Position < text.Length && IsSpace(text[Position]))
            {
                if (text[Position++] == '\n')
                {
                    _line++;
                    _lineStart = Position;
                }
            }
        }

        private void SkipComment()
        {
            int end = text.IndexOf('\n', Position);
            int stop = end < 0 ? text.Length : end;
            if (text.AsSpan(Position, stop - Position).Contains('\0'))
            {
                throw new ConfigException(Here, "NUL characters are not allowed");
            }

            Position = stop;
        }

        private ConfigLocation At(int position) => new(path, _line, position - _lineStart + 1);

        private static bool IsSpace(char c) => c is ' ' or '\t' or '\r' or '\n';

        private static string Printable(char c) => char.IsControl(c) ? $"\\x{(int)c:x2}" : c.ToString();

        private static string Unescape(ReadOnlySpan<char> raw)
        {
            if (!raw.Contains('\\'))
            {
                return raw.ToString();
            }

            var result = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c == '\\' && i + 1 < raw.Length)
                {
                    char next = raw[i + 1];
                    char? replaced = next switch
                    {
                        '"' or '\'' or '\\' => next,
                        't' => '\t',
                        'r' => '\r',
                        'n' => '\n',
                        _ => null,
                    };
                    if (replaced is not null)
                    {
                        result.Append(replaced.Value);
                        i++;
                        continue;
                    }
                }

                result.Append(c);
            }

            return result.ToString();
        }
    }
}
