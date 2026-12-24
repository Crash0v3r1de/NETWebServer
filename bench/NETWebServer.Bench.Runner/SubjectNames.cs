namespace NETWebServer.Bench.Runner;

internal static class SubjectNames
{
    /// <summary>Kestrel under a second name. Any difference between the two is noise.</summary>
    public const string KestrelAgain = "kestrel_again";

    public const string Nginx = "nginx";

    /// <summary>The engine that really runs for a name.</summary>
    public static string Engine(string subject) => subject == KestrelAgain ? "kestrel" : subject;
}

/// <summary>A subject in one form, with a number of processors.</summary>
internal sealed record Candidate(string Subject, string Form, int Processors)
{
    public override string ToString() => Processors == 0 ? $"{Subject} ({Form})" : $"{Subject} ({Form}, {Processors} processors)";
}
