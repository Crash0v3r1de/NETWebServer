namespace NETWebServer.Bench.Runner;

/// <summary>Where things are in a test package. The build script creates this layout.</summary>
internal sealed class Layout
{
    public Layout(string root, string? results)
    {
        Root = Path.GetFullPath(root);
        Results = Path.GetFullPath(results ?? Path.Combine(Root, "bench", "results"));

        // Each program needs its own, because both roles may run on one machine during development.
        Work = Path.Combine(Root, "work", $"{Environment.ProcessId}");
        Directory.CreateDirectory(Work);
    }

    public string Root { get; }

    public string Results { get; }

    /// <summary>For files that are needed only while running.</summary>
    public string Work { get; }

    public string Tools => Path.Combine(Root, "tools");

    public string Subject(string name) =>
        Path.Combine(Root, "bin", OperatingSystem.IsWindows() ? $"nws-bench-{name}.exe" : $"nws-bench-{name}");

    public string Definition(bool quick) => Path.Combine(Root, "bench", quick ? "quick.conf" : "bench.conf");
}
