using NETWebServer.Logging;
using NETWebServer.Server;

namespace NETWebServer.Docs.Tests;

/// <summary>The reference pages must list what the program has: nothing less and nothing else.</summary>
public sealed class ReferenceTests
{
    private static readonly HashSet<string> Places = [.. Features.Directives.SelectMany(d => d.Contexts).Select(Place)];

    [Fact]
    public void EveryDirectiveIsDocumentedWithItsPlaces()
    {
        var expected = Features.Directives.GroupBy(d => d.Name).ToDictionary(g => g.Key, g => List(g.SelectMany(d => d.Contexts).Select(Place)));
        var documented = new Dictionary<string, HashSet<string>>();
        foreach (string[] row in Page.Of("docs/directives.md").Rows().Where(r => r[0].StartsWith('`')))
        {
            string name = row[0].Trim('`').Split(' ')[0];
            bool family = name.StartsWith('_');
            string[] places = row[family ? 2 : 1].Split(", ");
            Assert.True(places.All(Places.Contains), $"unknown place in the row of {name}");
            foreach (string full in family ? row[1].Split(", ").Select(p => p + name) : [name])
            {
                documented.TryAdd(full, []);
                documented[full].UnionWith(places);
            }
        }

        var actual = documented.ToDictionary(p => p.Key, p => List(p.Value));
        string[] wrong = [.. expected.Keys.Union(actual.Keys).Where(k => expected.GetValueOrDefault(k) != actual.GetValueOrDefault(k)).Order()
            .Select(k => $"{k}: the program has [{expected.GetValueOrDefault(k)}], the page has [{actual.GetValueOrDefault(k)}]")];
        Assert.True(wrong.Length == 0, string.Join('\n', wrong));
    }

    [Fact]
    public void EveryMessageIsDocumented()
    {
        string[] documented = [.. Page.Of("docs/messages.md").Rows().Where(r => r[0].StartsWith("`E", StringComparison.Ordinal)).Select(r => r[0].Trim('`'))];
        string[] expected = [.. Enum.GetValues<LogEvent>().Where(e => e != LogEvent.None).Order().Select(e => $"E{(int)e}")];
        Assert.Equal(expected, documented);
    }

    private static string Place(string context) => context.Replace('/', ' ');

    private static string List(IEnumerable<string> places) => string.Join(", ", places.Distinct().Order(StringComparer.Ordinal));
}
