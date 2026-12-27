using System.Text.RegularExpressions;

namespace NETWebServer.Docs.Tests;

public sealed partial class LinkTests
{
    [Fact]
    public void LinksInsideTheRepositoryWork()
    {
        var broken = new List<string>();
        foreach (Page page in Page.All())
        {
            foreach (string target in page.Text().SelectMany(l => Link().Matches(Code().Replace(l, ""))).Select(m => m.Groups[1].Value).Where(t => !t.Contains("://", StringComparison.Ordinal)))
            {
                string[] parts = target.Split('#', 2);
                string path = parts[0].Length == 0 ? page.Path : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(page.Path)!, parts[0]));
                if (!Path.Exists(path) || (parts.Length == 2 && path.EndsWith(".md", StringComparison.Ordinal) && !new Page(path).Anchors().Contains(parts[1])))
                {
                    broken.Add($"{page.Name}: {target}");
                }
            }
        }

        Assert.True(broken.Count == 0, string.Join('\n', broken));
    }

    [GeneratedRegex(@"\]\(([^)\s]+)\)")]
    private static partial Regex Link();

    [GeneratedRegex("`[^`]*`")]
    private static partial Regex Code();
}
