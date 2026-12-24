using System.Collections.Frozen;
using System.Text;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http;

/// <summary>The built-in error pages. They say nothing about the server or the cause.</summary>
public static class ErrorPages
{
    private static readonly ReadOnlyMemory<byte> Html = "text/html"u8.ToArray();

    private static readonly FrozenDictionary<int, byte[]> Pages = Enumerable.Range(300, 300)
        .Where(status => !StatusLine.Reason(status).IsEmpty && status != 304)
        .ToFrozenDictionary(status => status, Build);

    public static void Set(HttpExchange exchange, int status)
    {
        ArgumentNullException.ThrowIfNull(exchange);
        exchange.ClearResponse();
        if (Pages.TryGetValue(status, out byte[]? page))
        {
            exchange.SetResponse(status, Html, page);
        }
        else
        {
            exchange.SetResponse(status, default, default);
        }

        exchange.IsBuiltInPage = true;
    }

    private static byte[] Build(int status)
    {
        string title = $"{status} {Encoding.ASCII.GetString(StatusLine.Reason(status))}";
        return Encoding.ASCII.GetBytes($"<!DOCTYPE html>\n<html><head><title>{title}</title></head><body><h1>{title}</h1></body></html>\n");
    }
}
