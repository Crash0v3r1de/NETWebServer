using System.Security.Cryptography;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Http;
using NETWebServer.Logging;
using NETWebServer.Platform;

namespace NETWebServer.Server;

/// <summary>A complete, checked configuration. It never changes; a reload builds a new one.</summary>
internal sealed class ServerConfig
{
    private ServerConfig(ConfigResult result)
    {
        Result = result;
        result.Root.Inherit<MainSettings>();
        Main = result.Root.Get<MainSettings>();
        ErrorLogs = Main.ErrorLogs.Count > 0 ? Main.ErrorLogs : [(result.Document.ResolvePath(Path.Combine("logs", "error.log")), LogLevel.Error)];
        AuditLogPath = Main.AuditLogPath ?? result.Document.ResolvePath(Path.Combine("logs", "audit.log"));
        ControlSocket = Main.ControlSocket ?? MainSettings.DefaultControlSocket(result.Document);
        Fingerprint = FingerprintOf(result.Document);
    }

    public ConfigResult Result { get; }

    public MainSettings Main { get; }

    public IReadOnlyList<(string Target, LogLevel Level)> ErrorLogs { get; }

    /// <summary>Empty when there is none.</summary>
    public string AuditLogPath { get; }

    /// <summary>Empty when there is none.</summary>
    public string ControlSocket { get; }

    /// <summary>A hash of every configuration file, so that the audit log shows which version was used.</summary>
    public string Fingerprint { get; }

    /// <summary>Loads and checks a configuration. Returns null and the problems if it cannot be used.</summary>
    public static ServerConfig? Load(string path, string prefix, out IReadOnlyList<ConfigProblem> problems)
    {
        ConfigResult result;
        try
        {
            result = new ConfigBinder(Features.Directives).Bind(ConfigDocument.Load(path, prefix));
        }
        catch (ConfigException e)
        {
            problems = [e.Problem];
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problems = [new ConfigProblem(new ConfigLocation(path, 1, 1), e.Message)];
            return null;
        }

        problems = result.Errors;
        if (!result.Ok)
        {
            return null;
        }

        var config = new ServerConfig(result);
        var errors = new List<ConfigProblem>();
        var overflows = new Dictionary<string, AccessLogSpec>(LogFiles.Comparer);
        using HttpConfig? tested = config.BuildHttp(
            spec =>
            {
                if (!overflows.TryAdd(LogFiles.Identity(spec.Path), spec) && overflows[LogFiles.Identity(spec.Path)].Overflow != spec.Overflow)
                {
                    errors.Add(new ConfigProblem(new ConfigLocation(path, 1, 1), $"\"{spec.Path}\" is already in use with a different \"overflow\" setting"));
                }

                return null;
            },
            errors);
        if (Encoding.UTF8.GetByteCount(config.ControlSocket) > LocalSocket.MaxPathBytes)
        {
            errors.Add(new ConfigProblem(
                new ConfigLocation(path, 1, 1),
                $"the default path of the control socket, \"{config.ControlSocket}\", is too long; choose another with \"control_socket\", or \"control_socket off\""));
        }

        problems = errors;
        return errors.Count == 0 ? config : null;
    }

    /// <summary>Builds the request settings for real use, with open logs. Returns null without a <c>http</c> block.</summary>
    /// <exception cref="ConfigException">Something has changed since the check, such as a certificate file.</exception>
    public HttpConfig? BuildHttp(Func<AccessLogSpec, AccessLog> openLog)
    {
        var errors = new List<ConfigProblem>();
        HttpConfig? http = BuildHttp(openLog, errors);
        if (errors.Count > 0)
        {
            http?.Dispose();
            throw new ConfigException(errors[0]);
        }

        return http;
    }

    private HttpConfig? BuildHttp(Func<AccessLogSpec, AccessLog?> openLog, List<ConfigProblem> errors) =>
        HttpConfig.Build(Result, Features.Http, openLog, errors);

    private static string FingerprintOf(ConfigDocument document)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (ConfigFile file in document.Files)
        {
            // The hash of each file's hash, so that text cannot move from one file to the next unnoticed.
            hash.AppendData(SHA256.HashData(file.ToBytes()));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
