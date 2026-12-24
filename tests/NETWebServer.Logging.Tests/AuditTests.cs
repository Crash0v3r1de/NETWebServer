namespace NETWebServer.Logging.Tests;

public sealed class AuditTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("nws-audit-").FullName;

    private string File1 => Path.Combine(_directory, "audit.log");

    public void Dispose() => Directory.Delete(_directory, true);

    private static IReadOnlyList<string> Check(params string[] files)
    {
        var check = new AuditCheck();
        return [.. files.SelectMany(check.Read)];
    }

    private void Fill(int count)
    {
        using var log = new AuditLog(File1);
        for (int i = 0; i < count; i++)
        {
            log.Write("reload", i % 2 == 0, "someone", $"entry {i}");
        }
    }

    [Fact]
    public void The_chain_goes_on_after_a_restart_and_in_a_new_file()
    {
        Fill(3);
        using (var log = new AuditLog(File1))
        {
            log.Write("start", true, "x", "");
            File.Move(File1, File1 + ".1");
            log.Reopen();
            log.Write("reopen", true, "x", "");
        }

        Fill(1);
        Assert.Equal(4, File.ReadAllLines(File1 + ".1").Length);
        Assert.Empty(Check(File1 + ".1", File1));

        // The newer file alone is fine too: the older one may be archived.
        Assert.Empty(Check(File1));
    }

    [Fact]
    public void Every_change_is_found()
    {
        Fill(5);
        string[] good = File.ReadAllLines(File1);
        void Expect(string problem, IEnumerable<string> lines)
        {
            File.WriteAllLines(File1, lines);
            Assert.Contains(problem, Assert.Single(Check(File1)), StringComparison.Ordinal);
        }

        Expect(":3: entry 4 was changed, or does not follow entry 2", good.Where((_, i) => i != 2));
        Expect(":3: entry 3 was changed", good.Select((l, i) => i == 2 ? l.Replace("someone", "nobody", StringComparison.Ordinal) : l));
        Expect(":2: not a complete entry", [good[0], "2026 forged", .. good[1..]]);
        Expect(":2: entry 1 was changed, or does not follow entry 1", [good[0], .. good]);
    }

    [Fact]
    public void A_torn_line_is_reported_and_the_chain_goes_on()
    {
        Fill(2);
        File.AppendAllText(File1, "2026-12-24T00:00:00.000Z 3 rel");
        Fill(1);
        Assert.Contains(":3: not a complete entry", Assert.Single(Check(File1)), StringComparison.Ordinal);
    }

    [Fact]
    public void Text_cannot_forge_a_line()
    {
        using (var log = new AuditLog(File1))
        {
            log.Write("reload", false, "a\" detail=\"b", "one\ntwo \\ \u202E \u0085" + new string('x', 5000));
        }

        string line = Assert.Single(File.ReadAllLines(File1));
        Assert.Contains("by=\"a\\u0022 detail=\\u0022b\" detail=\"one\\u000Atwo \\u005C \\u202E \\u0085", line, StringComparison.Ordinal);
        Assert.InRange(line.Length, 2000, 2300);
        Assert.Empty(Check(File1));
    }
}
