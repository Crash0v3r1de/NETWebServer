using NETWebServer.Configuration;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Fuzz;

internal static class Targets
{
    private static readonly Http1RequestParser Parser = new(Http1Oracle.MaxHeaders);

    public static readonly Dictionary<string, Action<byte[], Random>> All = new()
    {
        ["http1-head"] = Http1Head,
        ["http1-chunked"] = Http1Chunked,
        ["config"] = Config,
    };

    private static void Http1Head(byte[] input, Random random)
    {
        Http1Checks.Head(input, Parser, []);
        Http1Checks.Head(input, Parser, Splits(input, random));
    }

    private static void Http1Chunked(byte[] input, Random random)
    {
        Http1Checks.Chunked(input, []);
        Http1Checks.Chunked(input, Splits(input, random));
    }

    private static void Config(byte[] input, Random random)
    {
        ConfigFile file;
        try
        {
            file = ConfigParser.Parse("fuzz", input);
        }
        catch (ConfigException e) when (e.Problem.Location is { Line: > 0, Column: > 0 })
        {
            return;
        }

        if (!file.ToBytes().AsSpan().SequenceEqual(input))
        {
            throw new InvalidOperationException("writing back changed the file");
        }

        // An edit must keep every other directive as it was.
        var editor = new ConfigEditor(file);
        int before = Count(file.Directives);
        List<ConfigDirective> blocks = [.. file.Directives.Where(d => d.Block is not null)];
        ConfigDirective? block = blocks.Count > 0 ? blocks[random.Next(blocks.Count)] : null;
        editor.Add(block, "added", "x; y { } # \" ' \\");
        if (Count(editor.File.Directives) != before + 1)
        {
            throw new InvalidOperationException("adding one directive changed others");
        }
    }

    private static int Count(IReadOnlyList<ConfigDirective> directives) =>
        directives.Sum(d => 1 + (d.Block is null ? 0 : Count(d.Block)));

    private static int[] Splits(byte[] input, Random random)
    {
        int[] splits = new int[random.Next(1, 6)];
        for (int i = 0; i < splits.Length; i++)
        {
            splits[i] = random.Next(input.Length + 1);
        }

        Array.Sort(splits);
        return splits;
    }
}
