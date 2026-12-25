using NETWebServer.Http.Server.Tests;
using NETWebServer.Http.Access;
using NETWebServer.Http.StaticFiles;

namespace NETWebServer.Proxy.Tests;

/// <summary>Starts the real server parts with the proxy.</summary>
public abstract class ProxyTest
{
    private protected const string Get = "GET / HTTP/1.1\r\nHost: shop.example\r\nConnection: close\r\n\r\n";

    private protected static TestServer Start(string settings, string http = "") =>
        new(settings, http, extra: [new ProxyFeature(), new StaticFilesFeature(), new AccessFeature()]);

    /// <summary>Everything goes to one backend.</summary>
    private protected static TestServer Start(Backend backend, string settings = "", string http = "") =>
        Start($"location / {{ proxy_pass http://{backend.Address}; {settings} }}", http);

    private protected static string Request(string target, string headers = "", string method = "GET", string body = "") =>
        $"{method} {target} HTTP/1.1\r\nHost: shop.example\r\nConnection: close\r\n{headers}\r\n{body}";

    private protected static string Status(string response) => response.Length < 12 ? response : response[9..12];

    private protected static string Body(string response) => response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];

    /// <summary>Takes the chunk framing away.</summary>
    private protected static string Chunks(string body)
    {
        var text = new System.Text.StringBuilder();
        while (true)
        {
            int line = body.IndexOf("\r\n", StringComparison.Ordinal);
            Assert.True(line > 0, "the body has no end");
            int size = Convert.ToInt32(body[..line], 16);
            if (size == 0)
            {
                Assert.Equal("0\r\n\r\n", body);
                return text.ToString();
            }

            text.Append(body, line + 2, size);
            body = body[(line + size + 4)..];
        }
    }
}
