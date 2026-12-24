namespace NETWebServer.Configuration;

/// <summary>
/// Changes a configuration file while keeping everything else in it: comments, order, spacing and
/// includes. Each change replaces only the text it must and is parsed again straight away.
/// </summary>
public sealed class ConfigEditor(ConfigFile file)
{
    public ConfigFile File { get; private set; } = file;

    public bool Changed { get; private set; }

    /// <summary>Finds the directives at a path such as <c>http</c>, <c>server</c>, <c>listen</c>.</summary>
    public IEnumerable<ConfigDirective> Find(params ReadOnlySpan<string> path)
    {
        IEnumerable<ConfigDirective> level = File.Directives;
        for (int i = 0; i < path.Length; i++)
        {
            string name = path[i];
            level = i == 0
                ? level.Where(d => d.Name == name)
                : level.SelectMany(d => d.Block ?? []).Where(d => d.Name == name);
        }

        return level;
    }

    /// <summary>Replaces the parameters of a directive.</summary>
    public void SetArgs(ConfigDirective directive, params ReadOnlySpan<string> args)
    {
        ArgumentNullException.ThrowIfNull(directive);
        RequireOwn(directive);
        int start = directive.NameToken.End;
        int end = directive.Args.Count == 0 ? start : directive.Args[^1].End;
        Splice(start, end, Join(args));
    }

    /// <summary>Adds a directive at the end of a block, or at the end of the file when the block is null.</summary>
    public void Add(ConfigDirective? block, string name, params ReadOnlySpan<string> args)
    {
        ValidateName(name);
        string statement = name + Join(args) + ";";
        string newline = File.Text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        if (block is null)
        {
            string text = File.Text;
            string before = text.Length == 0 || text.EndsWith('\n') ? "" : newline;
            Splice(text.Length, text.Length, before + statement + newline);
            return;
        }

        RequireOwn(block);
        if (block.Block is null)
        {
            throw new ArgumentException($"\"{block.Name}\" is not a block.", nameof(block));
        }

        string outer = IndentAt(block.NameToken.Start);
        string inner = block.Block.Count > 0 ? IndentAt(block.Block[^1].NameToken.Start) : outer + "    ";

        // Insert before the closing brace. Text after the last line break is that brace's indent.
        int brace = block.End - 1;
        int lineStart = File.Text.LastIndexOf('\n', brace - 1) + 1;
        bool braceOnOwnLine = lineStart > block.Terminator && string.IsNullOrWhiteSpace(File.Text[lineStart..brace]);
        if (braceOnOwnLine)
        {
            Splice(lineStart, lineStart, inner + statement + newline);
        }
        else
        {
            Splice(brace, brace, newline + inner + statement + newline + outer);
        }
    }

    /// <summary>Removes a directive, and its line if nothing else is on it.</summary>
    public void Remove(ConfigDirective directive)
    {
        ArgumentNullException.ThrowIfNull(directive);
        RequireOwn(directive);
        int start = directive.NameToken.Start;
        int end = directive.End;
        int lineStart = start == 0 ? 0 : File.Text.LastIndexOf('\n', start - 1) + 1;
        int lineEnd = File.Text.IndexOf('\n', end);
        lineEnd = lineEnd < 0 ? File.Text.Length : lineEnd + 1;
        if (string.IsNullOrWhiteSpace(File.Text[lineStart..start]) && string.IsNullOrWhiteSpace(File.Text[end..lineEnd]))
        {
            (start, end) = (lineStart, lineEnd);
        }

        Splice(start, end, "");
    }

    /// <summary>
    /// Checks the whole configuration with this change in place, then replaces the file.
    /// Nothing is written if there is any error.
    /// </summary>
    /// <param name="mainFile">The main configuration file that includes this one, or this file itself.</param>
    /// <param name="binder">The directives the program supports.</param>
    /// <param name="validate">Further checks on the bound configuration, or null.</param>
    /// <param name="prefix">The prefix, or null to use the main file's directory.</param>
    public ConfigResult Save(string mainFile, ConfigBinder binder, Func<ConfigResult, ConfigResult>? validate = null, string? prefix = null)
    {
        ArgumentNullException.ThrowIfNull(binder);
        string target = Path.GetFullPath(File.Path);
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool used = false;
        ConfigDocument document = ConfigDocument.Load(mainFile, prefix, path =>
        {
            if (string.Equals(path, target, comparison))
            {
                used = true;
                return File;
            }

            return ConfigParser.ParseFile(path);
        });
        if (!used)
        {
            throw new InvalidOperationException($"\"{mainFile}\" does not include \"{target}\", so the change cannot be checked.");
        }

        ConfigResult result = binder.Bind(document);
        if (result.Ok && validate is not null)
        {
            result = validate(result);
        }

        if (result.Ok)
        {
            ConfigStore.Replace(target, File.ToBytes());
            Changed = false;
        }

        return result;
    }

    private void Splice(int start, int end, string replacement)
    {
        string text = string.Concat(File.Text.AsSpan(0, start), replacement, File.Text.AsSpan(end));
        File = ConfigParser.Parse(File.Path, text, File.HasByteOrderMark);
        Changed = true;
    }

    private void RequireOwn(ConfigDirective directive)
    {
        if (!Contains(File.Directives, directive))
        {
            throw new ArgumentException("The directive is from another file or from before an earlier change.", nameof(directive));
        }
    }

    private static bool Contains(IReadOnlyList<ConfigDirective> directives, ConfigDirective wanted) =>
        directives.Any(d => ReferenceEquals(d, wanted) || (d.Block is not null && Contains(d.Block, wanted)));

    private string IndentAt(int position)
    {
        int lineStart = position == 0 ? 0 : File.Text.LastIndexOf('\n', position - 1) + 1;
        int end = lineStart;
        while (end < position && File.Text[end] is ' ' or '\t')
        {
            end++;
        }

        return File.Text[lineStart..end];
    }

    private static string Join(ReadOnlySpan<string> args)
    {
        string joined = "";
        foreach (string arg in args)
        {
            joined += " " + ConfigValue.Quote(arg);
        }

        return joined;
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrEmpty(name) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
        {
            throw new ArgumentException($"\"{name}\" is not a valid directive name.", nameof(name));
        }
    }
}
