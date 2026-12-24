using NETWebServer.Configuration;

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
        return result.Ok ? new ServerConfig(result) : null;
    }
}
