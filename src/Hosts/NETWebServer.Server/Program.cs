using System.Reflection;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Platform;

namespace NETWebServer.Server;

internal static class Program
{
    private const int UsageError = 2;

    private static int Main(string[] args)
    {
        if (CommandLine.Parse(args, out string? error) is not { } options)
        {
            Console.Error.WriteLine($"netwebserver: {error}");
            Console.Error.WriteLine(CommandLine.Usage);
            return UsageError;
        }

        switch (options.Command)
        {
            case Command.Help:
                Console.WriteLine(CommandLine.Usage);
                return 0;
            case Command.Version:
                Console.WriteLine($"NETWebServer {Version} ({SystemInfo.Description})");
                return 0;
        }

        using Signals? signals = options.Command == Command.Run ? new Signals() : null;
        if (!SystemInfo.IsSupported)
        {
            Console.Error.WriteLine("netwebserver: this version of Windows is too old. Windows 10 version 1809 or Windows Server 2019 is needed.");
            return 1;
        }

        ServerConfig? config = ServerConfig.Load(options.ConfigPath, options.Prefix, out IReadOnlyList<ConfigProblem> problems);
        foreach (ConfigProblem problem in problems)
        {
            Console.Error.WriteLine($"netwebserver: [emerg] {Printable(problem.ToString())}");
        }

        if (config is null)
        {
            Console.Error.WriteLine($"netwebserver: configuration file {options.ConfigPath} test failed");
            return 1;
        }

        if (options.Command == Command.Run)
        {
            return ServerHost.Run(config, signals!);
        }

        foreach (ConfigProblem warning in config.Result.Warnings)
        {
            Console.Error.WriteLine($"netwebserver: [warn] {Printable(warning.ToString())}");
        }

        Console.Error.WriteLine($"netwebserver: configuration file {options.ConfigPath} test is successful");
        if (options.Command == Command.Dump)
        {
            Dump(config.Result.Document);
        }

        return 0;
    }

    internal static string Version { get; } =
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    private static void Dump(ConfigDocument document)
    {
        using Stream output = Console.OpenStandardOutput();
        foreach (ConfigFile file in document.Files.DistinctBy(f => f.Path))
        {
            output.Write(Encoding.UTF8.GetBytes($"# configuration file {file.Path}:\n"));
            output.Write(file.ToBytes());
            output.Write("\n"u8);
        }
    }

    private static string Printable(string text) => string.Concat(text.Select(c => char.IsControl(c) ? '?' : c));
}
