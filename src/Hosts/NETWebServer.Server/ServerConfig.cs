using NETWebServer.Configuration;
using NETWebServer.Http;

namespace NETWebServer.Server;

/// <summary>A complete, checked configuration. It never changes; a reload builds a new one.</summary>
internal sealed class ServerConfig
{
    private ServerConfig(ConfigResult result)
    {
        Result = result;
        result.Root.Inherit<MainSettings>();
        Main = result.Root.Get<MainSettings>();
    }

    public ConfigResult Result { get; }

    public MainSettings Main { get; }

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
        problems = errors;
        return errors.Count == 0 ? config : null;
    }

    /// <summary>Builds the request settings. Call it once more to open the logs when the server really starts.</summary>
    public HttpConfig? BuildHttp(Func<AccessLogSpec, AccessLog?> openLog, List<ConfigProblem> errors) =>
        HttpConfig.Build(Result, Features.Http, openLog, errors);
}
