using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NETWebServer.Platform.Process;

/// <summary>What to start. Nothing is taken over from this process unless it is named here.</summary>
/// <param name="Program">The absolute path of the program.</param>
/// <param name="Arguments">Its arguments, without the program itself.</param>
/// <param name="Environment">Its whole environment.</param>
/// <param name="Folder">Its working directory.</param>
/// <param name="Input">Becomes its standard input.</param>
/// <param name="Output">Becomes its standard output and standard error. Without it there are none, or on Linux those of this process.</param>
public sealed record ChildStart(
    string Program, IReadOnlyList<string> Arguments, IReadOnlyDictionary<string, string> Environment, string Folder, SafeHandle Input, SafeHandle? Output)
{
    /// <summary>Other handles it gets under the same numbers. Windows only.</summary>
    public IReadOnlyList<SafeHandle> Inherited { get; init; } = [];

    /// <summary>The most memory for the child and everything it starts, in bytes. Windows only; on Linux the service has the limit.</summary>
    public long MemoryLimit { get; init; }

    /// <summary>The most processes, with those it starts itself. Windows only.</summary>
    public int MaxProcesses { get; init; }
}

/// <summary>A program that was started here. Disposing it ends the program and everything the program started.</summary>
public abstract class ChildProcess : IDisposable
{
    /// <summary>Its number in the system.</summary>
    public int Id { get; protected init; }

    /// <summary>Ends when the program does, with its exit code. On Linux 128 and the signal, if a signal ended it.</summary>
    public abstract Task<int> Exited { get; }

    /// <summary>Memory in use, in bytes, or zero if it is not known.</summary>
    public abstract long Memory { get; }

    /// <exception cref="Win32Exception">The system refused to start it.</exception>
    public static ChildProcess Start(ChildStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (!Path.IsPathFullyQualified(start.Program))
        {
            throw new ArgumentException("The path of the program must be absolute.", nameof(start));
        }

        return OperatingSystem.IsWindows() ? new WindowsChild(start) : new UnixChild(start);
    }

    /// <summary>Asks the program to end after the work in progress. Linux only.</summary>
    /// <param name="signal">The signal that the program understands in this way.</param>
    public virtual void Signal(int signal) => throw new PlatformNotSupportedException();

    /// <summary>Ends the program and everything it started, now.</summary>
    public abstract void Kill();

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected abstract void Dispose(bool disposing);
}
