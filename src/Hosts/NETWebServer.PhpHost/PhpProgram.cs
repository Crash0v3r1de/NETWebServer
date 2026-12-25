using System.ComponentModel;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using Microsoft.Win32.SafeHandles;
using NETWebServer.Php.Contracts;
using NETWebServer.Platform.Process;

namespace NETWebServer.PhpHost;

/// <summary>PHP cannot be used, for a reason that the administrator must know.</summary>
internal sealed class PhpException(string message) : Exception(message);

/// <summary>A PHP that was found and tried out.</summary>
/// <param name="Path">The program.</param>
/// <param name="Version">Such as 8.4.2.</param>
/// <param name="IsManager">Whether it is PHP-FPM, which manages its workers itself.</param>
/// <param name="Description">What it says about itself.</param>
/// <param name="Messages">What else it wrote, for example about extensions that it cannot load.</param>
internal sealed record PhpProgram(string Path, Version Version, bool IsManager, string Description, IReadOnlyList<string> Messages)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    /// <summary>When the PHP project stops fixing security problems.</summary>
    private static readonly (Version Version, DateOnly End)[] Support =
    [
        (new Version(8, 2), new DateOnly(2026, 12, 31)),
        (new Version(8, 3), new DateOnly(2027, 12, 31)),
        (new Version(8, 4), new DateOnly(2028, 12, 31)),
        (new Version(8, 5), new DateOnly(2029, 12, 31)),
    ];

    /// <summary>Whether this version no longer gets fixes from the PHP project.</summary>
    public bool IsOutdated(DateOnly today)
    {
        var version = new Version(Version.Major, Version.Minor);
        return version < Support[0].Version || Array.Exists(Support, s => s.Version == version && s.End < today);
    }

    /// <summary>Finds PHP and runs it once, so that a problem shows before any worker is replaced.</summary>
    /// <exception cref="PhpException">There is no usable PHP.</exception>
    public static async Task<PhpProgram> FindAsync(PhpPool pool)
    {
        string path = pool.Binary ?? Known().FirstOrDefault(File.Exists)
            ?? throw new PhpException("PHP was not found; name the program with \"binary\"");
        if (!File.Exists(path))
        {
            throw new PhpException($"there is no \"{path}\"");
        }

        if (pool.Ini is { } ini && !CanRead(ini))
        {
            throw new PhpException($"cannot read \"{ini}\"");
        }

        (int code, string output) = await RunAsync(path, [.. pool.Ini is null ? (string[])[] : ["-c", pool.Ini], "-v"], pool).ConfigureAwait(false);
        string first = output.Split('\n').FirstOrDefault(l => l.StartsWith("PHP ", StringComparison.Ordinal) && l.Contains("(built", StringComparison.Ordinal))?.Trim() ?? "";
        string[] words = first.Split(' ');
        if (code != 0 || words.Length < 3 || !System.Version.TryParse(words[1].Split('-', '+')[0], out Version? version))
        {
            string hint = OperatingSystem.IsWindows() && code == unchecked((int)0xC0000135) ? "; a library is missing, usually the Visual C++ runtime that PHP needs" : "";
            throw new PhpException($"\"{path} -v\" ended with code {code}{hint}: {output.Trim()}");
        }

        bool isManager = words[2] == "(fpm-fcgi)";
        if (!isManager && words[2] != "(cgi-fcgi)")
        {
            throw new PhpException($"\"{path}\" is not {(OperatingSystem.IsWindows() ? "php-cgi.exe" : "php-fpm or php-cgi")}, but {words[2]}");
        }

        string[] messages = [.. output.Split('\n', StringSplitOptions.TrimEntries).Where(l => l.Contains("Warning:", StringComparison.Ordinal) || l.Contains("Error:", StringComparison.Ordinal))];
        return new PhpProgram(path, version, isManager, first, messages);
    }

    /// <summary>The settings that every worker gets. Those of the pool come first, so they cannot change the others.</summary>
    public static IEnumerable<KeyValuePair<string, string>> Settings(PhpPool pool)
    {
        foreach (KeyValuePair<string, string> value in pool.Values)
        {
            yield return value;
        }

        yield return new("memory_limit", pool.MemoryLimit.ToString(CultureInfo.InvariantCulture));

        // Otherwise PHP would look for a script further up when a file does not exist, and could
        // run code from an uploaded picture.
        yield return new("cgi.fix_pathinfo", "0");

        if (OperatingSystem.IsWindows())
        {
            // The web server never lets PHP act as it, so asking for that would only fail.
            yield return new("fastcgi.impersonate", "0");
        }

        yield return new("sys_temp_dir", Temporary(pool));
        yield return new("upload_tmp_dir", Temporary(pool));
        if (!pool.Values.Any(v => v.Key.StartsWith("session.", StringComparison.Ordinal)))
        {
            yield return new("session.save_path", Sessions(pool));
        }
    }

    /// <summary>The environment of PHP. Nothing of the service's own environment is passed on.</summary>
    public static Dictionary<string, string> EnvironmentOf(PhpPool pool, string program)
    {
        string temporary = Temporary(pool);
        if (!OperatingSystem.IsWindows())
        {
            return new() { ["PATH"] = "/usr/local/bin:/usr/bin:/bin", ["HOME"] = pool.Data, ["TMPDIR"] = temporary, ["LANG"] = "C.UTF-8" };
        }

        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string system = Environment.SystemDirectory;
        return new(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = windows,
            ["windir"] = windows,
            ["SystemDrive"] = System.IO.Path.GetPathRoot(windows)!.TrimEnd('\\'),
            ["ComSpec"] = System.IO.Path.Combine(system, "cmd.exe"),
            ["PATH"] = $"{system};{windows};{System.IO.Path.GetDirectoryName(program)}",
            ["PATHEXT"] = ".COM;.EXE;.BAT;.CMD",
            ["TEMP"] = temporary,
            ["TMP"] = temporary,
        };
    }

    public static string Temporary(PhpPool pool) => System.IO.Path.Combine(pool.Data, "temp");

    public static string Sessions(PhpPool pool) => System.IO.Path.Combine(pool.Data, "sessions");

    /// <summary>
    /// Places where only administrators can put a program. <c>C:\php</c> is not one of them: every
    /// user may create folders there.
    /// </summary>
    private static IEnumerable<string> Known()
    {
        if (OperatingSystem.IsWindows())
        {
            string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return [System.IO.Path.Combine(programs, "PHP", "current", "php-cgi.exe"), System.IO.Path.Combine(programs, "PHP", "php-cgi.exe")];
        }

        string[] managers = Directory.Exists("/usr/sbin") ? Directory.GetFiles("/usr/sbin", "php-fpm*") : [];
        return [.. managers.OrderByDescending(m => m, StringComparer.Ordinal), "/usr/bin/php-cgi"];
    }

    private static bool CanRead(string path)
    {
        try
        {
            File.OpenHandle(path).Dispose();
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task<(int Code, string Output)> RunAsync(string program, string[] arguments, PhpPool pool)
    {
        using SafeFileHandle nothing = File.OpenHandle(OperatingSystem.IsWindows() ? "NUL" : "/dev/null");
        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.None);
        try
        {
            using var child = ChildProcess.Start(new ChildStart(program, arguments, EnvironmentOf(pool, program), pool.Data, nothing, output.ClientSafePipeHandle));

            // Only the child may hold the other end now, or reading would never end.
            output.DisposeLocalCopyOfClientHandle();
            using var reader = new StreamReader(output, Encoding.UTF8);
            Task<string> text = Task.Run(reader.ReadToEnd);
            if (await Task.WhenAny(child.Exited, Task.Delay(Patience)).ConfigureAwait(false) != child.Exited)
            {
                child.Kill();
                await text.ConfigureAwait(false);
                throw new PhpException($"\"{program}\" did not answer in {Patience.TotalSeconds} seconds");
            }

            return (await child.Exited.ConfigureAwait(false), await text.ConfigureAwait(false));
        }
        catch (Win32Exception e)
        {
            throw new PhpException($"cannot start \"{program}\": {e.Message}");
        }
    }
}
