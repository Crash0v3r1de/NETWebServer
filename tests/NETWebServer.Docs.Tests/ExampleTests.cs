using System.Net.Quic;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using NETWebServer.Http.Features.Tests;
using NETWebServer.Http.Gateway;
using NETWebServer.Server;

namespace NETWebServer.Docs.Tests;

/// <summary>Every configuration in the documentation must be one that the server accepts. Left out are those with a line "...", and those that this system cannot run.</summary>
public sealed partial class ExampleTests : IDisposable
{
    // Where an example without "http {" may belong. "#" stands for the example.
    private static readonly string[] Places =
    [
        "#",
        "http {\n#\n}",
        "http { server { listen 127.0.0.1:8080;\n#\n} }",
        "http { server { listen 127.0.0.1:8080; location / {\n#\n} } }",
        "stream {\n#\n}",
        "http { upstream one { server 127.0.0.1:8080;\n#\n} }",
    ];

    // Files that examples name. They are replaced by files made for the test.
    private static readonly (string Ending, string File)[] Files =
    [
        ("ssl_certificate_key", "site.key"), ("ssl_client_certificate", "ca.pem"), ("ssl_trusted_certificate", "ca.pem"), ("ssl_certificate", "site.pem"),
        ("ssl_password_file", "passwords"), ("auth_basic_user_file", "users"), ("auth_api_key_file", "keys"), ("auth_jwt_key_file", "tokens.json"),
    ];

    private readonly Certificates _files = new();

    public ExampleTests()
    {
        using X509Certificate2 authority = Certificates.Authority("Example CA");
        using X509Certificate2 site = Certificates.Issue(authority, "example.com");
        _files.Write("site", site);
        _files.Write("ca", authority);
        Write("passwords", "secret\n");
        Write("users", "ada:" + PasswordHash.Create("secret") + "\n");
        Write("keys", ApiKey.Create("ada").Line + "\n");
        Write("tokens.json", """{"keys":[{"kty":"oct","kid":"1","k":"MDEyMzQ1Njc4OTAxMjM0NTY3ODkwMTIzNDU2Nzg5MDE"}]}""");
    }

    public void Dispose() => _files.Dispose();

    [Fact]
    public void TheServerAcceptsEveryExample()
    {
        var refused = new List<string>();
        int count = 0;
        foreach (Page page in Page.All())
        {
            foreach ((int line, string text) in page.Code("nginx").Where(c => CanBeTried(c.Text)))
            {
                count++;
                string example = Example(text);
                string[] places = Complete().IsMatch(text) ? ["#"] : Places;
                string[] problems = [.. places.Select(p => Problem(p.Replace("#", example, StringComparison.Ordinal))).TakeWhile(p => p.Length > 0)];
                if (problems.Length == places.Length)
                {
                    refused.Add($"{page.Name}:{line}: {string.Join("\n    ", problems)}");
                }
            }
        }

        Assert.True(count > 40, "the examples were not found");
        Assert.True(refused.Count == 0, string.Join('\n', refused));
    }

    private static bool CanBeTried(string text) =>
        !text.Contains("\n...\n", StringComparison.Ordinal)
        && (OperatingSystem.IsWindows() || !text.Contains("C:/", StringComparison.Ordinal))
        && (QuicListener.IsSupported || !text.Contains(" quic;", StringComparison.Ordinal));

    private string Example(string text)
    {
        foreach ((string ending, string file) in Files)
        {
            text = Regex.Replace(text, $@"(?<=\b(\w+_)?{ending}\s+)[^\s;$]+(?=;)", _files.Root + "/" + file);
        }

        return text;
    }

    private string Problem(string text)
    {
        string path = Path.Combine(_files.Root, "example.conf");
        File.WriteAllText(path, text);
        return ServerConfig.Load(path, _files.Root, out var problems) is not null ? "" : string.Join(" / ", problems.Take(3).Select(p => $"{p.Location.Line}: {p.Message}"));
    }

    private void Write(string name, string text)
    {
        string path = Path.Combine(_files.Root, name);
        File.WriteAllText(path, text);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [GeneratedRegex(@"^(http|stream) *\{", RegexOptions.Multiline)]
    private static partial Regex Complete();
}
