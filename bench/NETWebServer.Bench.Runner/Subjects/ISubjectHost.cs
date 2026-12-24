using System.Net;
using NETWebServer.Bench.Common;

namespace NETWebServer.Bench.Runner.Subjects;

/// <summary>What a started subject reports.</summary>
/// <param name="Server">Where it accepts connections.</param>
/// <param name="StartupMs">From starting the program to accepting connections.</param>
/// <param name="ProgramBytes">Size of the program file.</param>
/// <param name="Config">Its configuration file, for the results.</param>
internal sealed record StartedSubject(IPEndPoint Server, double StartupMs, long ProgramBytes, string Config);

/// <summary>Starts and watches subjects, on this machine or on the server machine.</summary>
internal interface ISubjectHost : IAsyncDisposable
{
    /// <summary>True when the load comes from the same machine.</summary>
    bool IsLocal { get; }

    /// <summary>windows or linux.</summary>
    string Os { get; }

    /// <summary>Lines for environment.txt.</summary>
    string Environment { get; }

    /// <summary>Whether software on the subject's machine rewrites HTTP.</summary>
    Task<bool> IsHttpFilteredAsync(CancellationToken stop);

    /// <summary>The subjects that can be started.</summary>
    IReadOnlyList<string> Available { get; }

    /// <exception cref="SubjectUnavailableException">The subject does not have this form.</exception>
    /// <exception cref="SubjectFailedException">The subject did not start.</exception>
    Task<StartedSubject> StartAsync(Candidate candidate, string scenario, CancellationToken stop);

    Task<Counters> CountersAsync(CancellationToken stop);

    /// <summary>Makes the subject collect all garbage, so that only live memory remains.</summary>
    Task CollectAsync(CancellationToken stop);

    /// <summary>Stops the running subject, if there is one.</summary>
    Task StopAsync();
}

/// <summary>The subject cannot do this and says so. It is left out with a note.</summary>
internal sealed class SubjectUnavailableException(string message) : Exception(message);

/// <summary>The subject crashed, stopped or did not answer.</summary>
internal sealed class SubjectFailedException(string message) : Exception(message);
