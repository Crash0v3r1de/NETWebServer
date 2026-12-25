using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace NETWebServer.Architecture.Tests;

/// <summary>Rules of the project structure that a compiler setting cannot express.</summary>
public partial class ArchitectureTests
{
    private static readonly string Root = FindRoot();

    private static readonly string[] MayUsePInvoke = ["NETWebServer.Platform", "NETWebServer.Platform.Process"];

    public static TheoryData<string> Projects =>
        [.. Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.csproj", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(Root, p)).Order()];

    [Theory]
    [MemberData(nameof(Projects))]
    public void Has_a_readme_and_no_packages(string project)
    {
        string path = Path.Combine(Root, project);
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "README.md")), "README.md is missing");
        XDocument xml = XDocument.Load(path);
        Assert.Empty(xml.Descendants("PackageReference"));
        Assert.Empty(xml.Descendants("FrameworkReference"));
        Assert.DoesNotContain(xml.Descendants("ProjectReference"), r => ((string)r.Attribute("Include")!).Contains("bench", StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Projects))]
    public void Source_follows_the_rules(string project)
    {
        string name = Path.GetFileNameWithoutExtension(project);
        foreach ((string file, string code) in Sources(project))
        {
            if (!MayUsePInvoke.Contains(name))
            {
                Assert.False(PInvoke().IsMatch(code), $"{file} uses P/Invoke or unsafe code");
                Assert.False(code.Contains("SuppressGCTransition", StringComparison.Ordinal), file);
            }

            if (name != "NETWebServer.Platform.Process")
            {
                Assert.False(SystemProcess().IsMatch(code), $"{file} starts a process without the limits of Platform.Process");
            }

            if (name != "NETWebServer.Platform")
            {
                Assert.False(EnvironmentSettings().IsMatch(code), $"{file} reads an environment variable");
            }

            if (name.StartsWith("NETWebServer.Protocols.", StringComparison.Ordinal))
            {
                Assert.False(InputOutput().IsMatch(code), $"{file} uses sockets, files, threads or the clock");
            }

            Assert.False(MutableStatic().IsMatch(code), $"{file} has a static field that can change; shared state belongs behind an object (D2)");
        }
    }

    [Fact]
    public void The_web_server_cannot_start_processes()
    {
        string server = Path.Combine(Root, "src", "Hosts", "NETWebServer.Server", "NETWebServer.Server.csproj");
        Assert.DoesNotContain("Platform.Process", File.ReadAllText(server), StringComparison.Ordinal);
    }

    /// <summary>It runs next to the scripts of others, so it has nothing that they could want or attack.</summary>
    [Fact]
    public void The_php_host_has_only_what_it_needs()
    {
        string project = Path.Combine("src", "Hosts", "NETWebServer.PhpHost", "NETWebServer.PhpHost.csproj");
        var seen = new HashSet<string>();
        var open = new Queue<string>([Path.Combine(Root, project)]);
        while (open.TryDequeue(out string? path))
        {
            if (seen.Add(Path.GetFileNameWithoutExtension(path)))
            {
                foreach (XElement reference in XDocument.Load(path).Descendants("ProjectReference"))
                {
                    open.Enqueue(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, (string)reference.Attribute("Include")!)));
                }
            }
        }

        Assert.Equal(
            ["Configuration", "Core", "Logging", "Php.Contracts", "PhpHost", "Platform", "Platform.Process"],
            seen.Select(n => n["NETWebServer.".Length..]).Order(StringComparer.Ordinal));
        Assert.All(Sources(project), s => Assert.DoesNotContain("System.Net.Security", s.Code, StringComparison.Ordinal));
    }

    private static IEnumerable<(string File, string Code)> Sources(string project)
    {
        string directory = Path.GetDirectoryName(Path.Combine(Root, project))!;
        return Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
            .Select(f => (Path.GetRelativePath(Root, f), Comments().Replace(File.ReadAllText(f), "")));
    }

    private static string FindRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "NETWebServer.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("The repository was not found.");
    }

    [GeneratedRegex(@"//[^\n]*")]
    private static partial Regex Comments();

    [GeneratedRegex(@"\b(DllImport|LibraryImport|unsafe)\b")]
    private static partial Regex PInvoke();

    [GeneratedRegex(@"\bProcess\.Start\b|\bProcessStartInfo\b")]
    private static partial Regex SystemProcess();

    [GeneratedRegex(@"\bGetEnvironmentVariables?\b|\bExpandEnvironmentVariables\b")]
    private static partial Regex EnvironmentSettings();

    [GeneratedRegex(@"System\.Net|System\.IO\.(File|Stream)|\bFile\.|\bSocket\b|\bThread\b|\bTask\b|\bDateTime(Offset)?\.(Utc)?(Now|Today)\b|\bStopwatch\b|TickCount|TimeProvider")]
    private static partial Regex InputOutput();

    // ThreadStatic scratch buffers are allowed, because they hold no state between calls.
    [GeneratedRegex(@"^\s*(public|internal|private|protected)\s+static\s+(?!readonly|partial|async|implicit|explicit|extern|class|ref|unsafe|bool operator)(volatile\s+)?[\w<>\[\],\.\? ]+\s+_?\w+\s*(=[^>]|;)(?<!\bThreadStatic)", RegexOptions.Multiline)]
    private static partial Regex MutableStatic();
}
