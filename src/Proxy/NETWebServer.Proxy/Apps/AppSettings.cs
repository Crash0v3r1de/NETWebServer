using System.Text;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Net;
using NETWebServer.Protocols.Cgi;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>One parameter for an application, such as <c>fastcgi_param</c>.</summary>
/// <param name="Name">The name.</param>
/// <param name="Value">The value.</param>
/// <param name="IfNotEmpty">Whether to leave it out if the value is empty.</param>
internal sealed record AppParameter(string Name, ValueTemplate Value, bool IfNotEmpty)
{
    public byte[] NameBytes { get; } = Encoding.UTF8.GetBytes(Name);
}

/// <summary>What a location needs for a server that does not speak HTTP. Never changes after it is built.</summary>
internal sealed class AppSettings
{
    /// <summary>How parameters are written, or null for memcached, which has none.</summary>
    public CgiProtocol? Protocol { get; init; }

    /// <summary>Makes the response look like that of a CGI program. Always the same object for one protocol.</summary>
    public required Func<Transport, BufferPool, Translator> Wrap { get; init; }

    public AppParameter[] Parameters { get; init; } = [];

    public byte Modifier1 { get; init; }

    public byte Modifier2 { get; init; }

    /// <summary>Divides a path into the script and what follows it.</summary>
    public ByteRegex? Split { get; init; }

    /// <summary>Added to a path that ends with a slash.</summary>
    public byte[] Index { get; init; } = [];

    /// <summary>The path of the script to check, or null for no check.</summary>
    public ValueTemplate? CheckedScript { get; init; }

    public ValueTemplate? DocumentRoot { get; init; }

    public string[] ScriptExtensions { get; init; } = [];

    /// <summary>Folders inside the document root where nothing may run.</summary>
    public string[] DeniedFolders { get; init; } = [];

    /// <summary>The key to look up in memcached.</summary>
    public ValueTemplate? Key { get; init; }

    /// <summary>The bit in a value's flags that means "gzip".</summary>
    public uint GzipFlag { get; init; }

    /// <summary>Whether the configuration sets a parameter, so that a header must not.</summary>
    public bool Sets(ReadOnlySpan<byte> name)
    {
        foreach (AppParameter parameter in Parameters)
        {
            if (name.SequenceEqual(parameter.NameBytes))
            {
                return true;
            }
        }

        return false;
    }

    public void WriteScriptName(HttpExchange exchange, ref ByteWriter writer)
    {
        ReadOnlySpan<byte> path = exchange.Path;
        if (Split is not null && Split.TrySplit(path, out Range script, out _))
        {
            path = path[script];
        }

        writer.Append(path);
        if (path.EndsWith("/"u8))
        {
            writer.Append(Index);
        }
    }

    public bool WritePathInfo(HttpExchange exchange, ref ByteWriter writer)
    {
        if (Split is null || !Split.TrySplit(exchange.Path, out _, out Range info))
        {
            return false;
        }

        ReadOnlySpan<byte> found = exchange.Path[info];
        writer.Append(found);
        return !found.IsEmpty;
    }
}

/// <summary>The <c>$fastcgi_*</c> variables.</summary>
internal static class AppVariables
{
    public static void Define(HttpVariables variables)
    {
        variables.Define("fastcgi_script_name", static (e, ref w) =>
        {
            if (e.Location?.Find<AppSettings>() is { } app)
            {
                app.WriteScriptName(e, ref w);
            }
            else
            {
                w.Append(e.Path);
            }

            return true;
        });
        variables.Define("fastcgi_path_info", static (e, ref w) => e.Location?.Find<AppSettings>() is { } app && app.WritePathInfo(e, ref w));
    }
}
