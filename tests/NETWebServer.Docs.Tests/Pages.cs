using System.Text;
using System.Text.RegularExpressions;

namespace NETWebServer.Docs.Tests;

/// <summary>One Markdown file of the repository.</summary>
internal sealed partial class Page(string path)
{
    private static readonly string[] Folders = ["docs", "src", "tests", "tools", "bench"];

    public static string Repository { get; } = FindRepository();

    public string Path { get; } = path;

    public string Name => System.IO.Path.GetRelativePath(Repository, Path).Replace('\\', '/');

    public string[] Lines { get; } = File.ReadAllLines(path);

    public static IEnumerable<Page> All() => Directory.EnumerateFiles(Repository, "*.md")
        .Concat(Folders.SelectMany(f => Directory.EnumerateFiles(System.IO.Path.Combine(Repository, f), "*.md", SearchOption.AllDirectories)))
        .Order(StringComparer.Ordinal).Select(p => new Page(p));

    public static Page Of(string name) => new(System.IO.Path.Combine(Repository, name));

    /// <summary>The cells of each row of each table, without the title rows.</summary>
    public IEnumerable<string[]> Rows() => Text().Where(l => l.StartsWith('|') && !l.StartsWith("|---", StringComparison.Ordinal))
        .Select(l => UnescapedBar().Split(l.Trim('|')).Select(c => c.Trim().Replace("\\|", "|", StringComparison.Ordinal)).ToArray());

    /// <summary>The lines outside code blocks.</summary>
    public IEnumerable<string> Text()
    {
        bool code = false;
        foreach (string line in Lines)
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                code = !code;
            }
            else if (!code)
            {
                yield return line;
            }
        }
    }

    /// <summary>The code blocks in one language, with the number of the first line of each.</summary>
    public IEnumerable<(int Line, string Text)> Code(string language)
    {
        StringBuilder? block = null;
        int start = 0;
        for (int i = 0; i < Lines.Length; i++)
        {
            string line = Lines[i];
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                if (block is not null)
                {
                    yield return (start, block.ToString());
                    block = null;
                }
                else
                {
                    // A block in another language is read as well, so that its end is not taken for a beginning.
                    start = i + 2;
                    block = new StringBuilder();
                    if (line[3..] != language)
                    {
                        while (++i < Lines.Length && !Lines[i].StartsWith("```", StringComparison.Ordinal))
                        {
                        }

                        block = null;
                    }
                }
            }
            else
            {
                block?.Append(line).Append('\n');
            }
        }
    }

    /// <summary>The names that a link can use after "#", made from the headings as GitHub does it.</summary>
    public HashSet<string> Anchors()
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in Text().Where(l => Heading().IsMatch(l)))
        {
            string text = NotInAnchor().Replace(LinkText().Replace(Heading().Replace(line, ""), "$1").ToLowerInvariant(), "").Replace(' ', '-');
            string name = text;
            for (int i = 1; !found.Add(name); i++)
            {
                name = $"{text}-{i}";
            }
        }

        return found;
    }

    private static string FindRepository()
    {
        string? folder = AppContext.BaseDirectory;
        while (folder is not null && !File.Exists(System.IO.Path.Combine(folder, "NETWebServer.slnx")))
        {
            folder = System.IO.Path.GetDirectoryName(folder);
        }

        return folder ?? throw new InvalidOperationException("the repository was not found");
    }

    [GeneratedRegex(@"(?<!\\)\|")]
    private static partial Regex UnescapedBar();

    [GeneratedRegex("^#{1,6} +")]
    private static partial Regex Heading();

    [GeneratedRegex(@"\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex LinkText();

    [GeneratedRegex(@"[^\p{L}\p{N}_ -]")]
    private static partial Regex NotInAnchor();
}
