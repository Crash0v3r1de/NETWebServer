using System.ComponentModel;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Http.Gateway;
using NETWebServer.Logging;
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
            case Command.CheckAudit:
                return CheckAudit(options.AuditFiles);
            case Command.Send:
                return Send(options);
            case Command.NewApiKey:
                (string key, string line) = ApiKey.Create(options.UserName);
                Console.Error.WriteLine("The key, for the program that calls. It cannot be shown again:");
                Console.WriteLine(key);
                Console.Error.WriteLine("The line for \"auth_api_key_file\":");
                Console.WriteLine(line);
                return 0;
            case Command.HashPassword:
                return HashPassword(options.UserName);
        }

        if (options is { IsService: true, Command: Command.Run } && OperatingSystem.IsWindows())
        {
            return RunAsService(options);
        }

        using Commands? commands = options.Command == Command.Run ? new Commands() : null;
        return Load(options, commands, new ServiceNotifier());
    }

    /// <summary>The password is never a parameter, because other users can see those of every program.</summary>
    private static int HashPassword(string name)
    {
        string? password;
        if (Console.IsInputRedirected)
        {
            password = Console.ReadLine();
        }
        else
        {
            Console.Error.Write("Password: ");
            password = ReadHidden();
            Console.Error.Write("Again: ");
            if (ReadHidden() != password)
            {
                Console.Error.WriteLine("netwebserver: the passwords are not the same");
                return 1;
            }
        }

        if (string.IsNullOrEmpty(password))
        {
            Console.Error.WriteLine("netwebserver: there is no password");
            return 1;
        }

        Console.WriteLine($"{name}:{PasswordHash.Create(password)}");
        return 0;
    }

    private static string ReadHidden()
    {
        var text = new StringBuilder();
        while (Console.ReadKey(intercept: true) is { Key: not ConsoleKey.Enter } key)
        {
            if (key.Key != ConsoleKey.Backspace)
            {
                text.Append(key.KeyChar);
            }
            else if (text.Length > 0)
            {
                text.Length--;
            }
        }

        Console.Error.WriteLine();
        return text.ToString();
    }

    private static int Load(CommandLine options, Commands? commands, ServiceNotifier service)
    {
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
            return ServerHost.Run(options, config, commands!, service);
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

    [SupportedOSPlatform("windows")]
    private static int RunAsService(CommandLine options)
    {
        const string Name = "NETWebServer";
        int result = 1;
        try
        {
            WindowsService.Run(Name, service =>
            {
                // A service has no console. The event log is where an administrator looks if it does not start.
                Console.SetError(new EventWriter(Name));
                using var commands = new Commands();
                service.StopRequested = () => commands.Add(new CommandRequest(ServerCommand.Quit, "the service manager"));
                service.ReloadRequested = () => commands.Add(new CommandRequest(ServerCommand.Reload, "the service manager"));
                return result = Load(options, commands, new ServiceNotifier(service));
            });
            return result;
        }
        catch (Win32Exception e)
        {
            Console.Error.WriteLine($"netwebserver: --service is only for the Windows service manager: {e.Message}");
            return UsageError;
        }
    }

    private static int Send(CommandLine options)
    {
        // Only the path of the socket is needed here. The server checks the rest and reports it.
        string? problem;
        try
        {
            string path = MainSettings.FindControlSocket(ConfigDocument.Load(options.ConfigPath, options.Prefix));
            problem = path.Length == 0 ? "\"control_socket\" is off, so there is no way to reach the server" : ControlClient.Send(path, options.Purge?.ToString() ?? options.Signal.ToString().ToLowerInvariant());
        }
        catch (Exception e) when (e is ConfigException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            problem = e.Message;
        }

        foreach (string line in problem?.Split('\n') ?? [])
        {
            Console.Error.WriteLine($"netwebserver: [error] {Printable(line)}");
        }

        return problem is null ? 0 : 1;
    }

    private static int CheckAudit(IReadOnlyList<string> files)
    {
        var check = new AuditCheck();
        int problems = 0;
        try
        {
            foreach (string problem in files.SelectMany(check.Read))
            {
                problems++;
                Console.Error.WriteLine($"netwebserver: {Printable(problem)}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"netwebserver: {Printable(e.Message)}");
            return 1;
        }

        Console.WriteLine($"{check.Good} entries are intact, {problems} problems were found");
        return problems == 0 ? 0 : 1;
    }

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

    /// <summary>Writes each message to the Windows event log.</summary>
    [SupportedOSPlatform("windows")]
    private sealed class EventWriter(string source) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value) => Write(value.ToString());

        public override void Write(string? value) => WindowsService.WriteEvent(source, value ?? "");

        public override void WriteLine(string? value) => Write(value);
    }
}
