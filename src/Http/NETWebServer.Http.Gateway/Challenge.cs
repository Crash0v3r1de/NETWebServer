using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Logging;
using NETWebServer.Protocols.Jwt;

namespace NETWebServer.Http.Gateway;

/// <summary>What the checks found out about a request, for variables.</summary>
internal sealed record Verified
{
    public JwtToken? Token { get; init; }

    public ReadOnlyMemory<byte> KeyName { get; init; }

    public static Verified Of(HttpExchange exchange) => exchange.Credentials as Verified ?? new Verified();
}

/// <summary>What the ways to prove who one is have in common.</summary>
internal static class Challenge
{
    /// <summary>Reads the name of a protected area. Returns an empty text for "off" and null after an error.</summary>
    public static string? Realm(DirectiveContext context)
    {
        string realm = context.Arg(0);
        if (realm == "off")
        {
            return "";
        }

        if (realm.Length is 0 or > 200 || realm.Any(c => c is < ' ' or > '~' or '"' or '\\' or '$'))
        {
            context.Error(0, "the name of the area may have 1 to 200 letters, digits, spaces and other signs of ASCII, but no quotes, backslashes or variables");
            return null;
        }

        return realm;
    }

    public static AccessResult Deny(HttpExchange exchange, byte[] challenge)
    {
        ErrorPages.Set(exchange, 401);
        exchange.AddHeader("WWW-Authenticate"u8, challenge);
        return AccessResult.Denied;
    }

    /// <summary>A request without any proof is normal. Browsers begin like that.</summary>
    public static void LogMissing(HttpExchange exchange, string what) => Log(exchange, LogLevel.Info, $"sent no {what}");

    /// <summary>A wrong one may be an attack.</summary>
    public static void LogDenied(HttpExchange exchange, string problem) => Log(exchange, LogLevel.Warning, problem);

    private static void Log(HttpExchange exchange, LogLevel level, string problem)
    {
        ErrorLog log = exchange.Services.Log;
        if (log.IsEnabled(level))
        {
            log.Write(level, LogEvent.AccessDenied,
                $"client {exchange.Client} {problem}, request \"{Encoding.Latin1.GetString(exchange.MethodName)} {Encoding.Latin1.GetString(exchange.Path)}\"");
        }
    }

    /// <summary>Reads a file of short lines. Reports an error and returns null if that is not possible.</summary>
    public static IReadOnlyList<(int Number, string Name, string Value)>? ReadNames(DirectiveContext context, string form)
    {
        string path = context.Document.ResolveConfigPath(context.Arg(0));
        try
        {
            if (new FileInfo(path).Length > 16 * 1024 * 1024)
            {
                context.Error(0, $"\"{path}\" is larger than 16 MB");
                return null;
            }

            var result = new List<(int, string, string)>();
            int number = 0;
            foreach (string line in File.ReadLines(path))
            {
                number++;
                if (line.Length == 0 || line[0] == '#')
                {
                    continue;
                }

                int colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon < 1 || line.AsSpan(0, colon).ContainsAnyInRange('\0', '\x1f'))
                {
                    context.Error(0, $"\"{path}\", line {number}: it must have the form {form}");
                    return null;
                }

                // nginx allows a comment after another colon.
                result.Add((number, line[..colon], line[(colon + 1)..].Split(':')[0].Trim()));
            }

            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            context.Error(0, $"cannot read \"{path}\": {e.Message}");
            return null;
        }
    }
}
