using System.Security.Cryptography;
using System.Text;
using NETWebServer.Configuration;

namespace NETWebServer.Http.Gateway;

/// <summary>Makes keys for programs that call an API.</summary>
public static class ApiKey
{
    /// <summary>A new key, and the line for the file. The key itself is not stored anywhere.</summary>
    public static (string Key, string Line) Create(string name)
    {
        string key = "nws_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        return (key, $"{name}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(key)))}");
    }
}

/// <summary><c>auth_api_key</c> and <c>auth_api_key_file</c>.</summary>
internal sealed class ApiKeySettings : IConfigSettings
{
    /// <summary>Empty for "off".</summary>
    public string? Realm { get; private set; }

    public ValueTemplate? Source { get; private set; }

    /// <summary>The names of the keys by their hash. Finding a hash says nothing about the key, so the time it takes is no secret.</summary>
    public Dictionary<string, byte[]>? Names { get; private set; }

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (ApiKeySettings?)outer;
        Source ??= Realm is null ? from?.Source : null;
        Realm ??= from?.Realm;
        Names ??= from?.Names;
    }

    public static void SetRealm(DirectiveContext context)
    {
        var settings = context.Scope.Get<ApiKeySettings>();
        settings.Realm = Challenge.Realm(context);
        string source = "$http_x_api_key";
        if (context.ArgCount == 2)
        {
            if (!context.Arg(1).StartsWith("key=$", StringComparison.Ordinal))
            {
                context.Error(1, "the second parameter must be \"key=\" and a variable, for example \"key=$http_x_api_key\"");
                return;
            }

            source = context.Arg(1)[4..];
        }

        settings.Source = ValueTemplate.Compile(source, context, context.ArgCount - 1);
    }

    public static void LoadKeys(DirectiveContext context)
    {
        if (Challenge.ReadNames(context, "name:hash, as \"netwebserver --new-api-key\" makes it") is not { } lines)
        {
            return;
        }

        var names = new Dictionary<string, byte[]>();
        foreach ((int number, string name, string value) in lines)
        {
            if (value.Length != 64 || !value.All(char.IsAsciiHexDigit))
            {
                context.Error(0, $"line {number}, key \"{name}\": the hash must have 64 hexadecimal digits; keys themselves do not belong in the file");
            }
            else if (!names.TryAdd(value.ToLowerInvariant(), Encoding.UTF8.GetBytes(name)))
            {
                context.Error(0, $"line {number}: this key is there twice");
            }
        }

        context.Scope.Get<ApiKeySettings>().Names = names;
    }
}

internal sealed class ApiKeyRule(ApiKeySettings settings) : IAccessRule
{
    private readonly Dictionary<string, byte[]>.AlternateLookup<ReadOnlySpan<char>> _names = settings.Names!.GetAlternateLookup<ReadOnlySpan<char>>();
    private readonly ValueTemplate _source = settings.Source!;
    private readonly byte[] _challenge = Encoding.ASCII.GetBytes($"ApiKey realm=\"{settings.Realm}\"");

    public ValueTask<AccessResult> CheckAsync(HttpExchange exchange) => new(Check(exchange));

    private AccessResult Check(HttpExchange exchange)
    {
        ReadOnlyMemory<byte> key = _source.Evaluate(exchange);
        if (key.IsEmpty)
        {
            Challenge.LogMissing(exchange, "API key");
            return Challenge.Deny(exchange, _challenge);
        }

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        Span<char> text = stackalloc char[2 * SHA256.HashSizeInBytes];
        SHA256.HashData(key.Span, hash);
        Convert.TryToHexStringLower(hash, text, out _);
        if (!_names.TryGetValue(text, out byte[]? name))
        {
            Challenge.LogDenied(exchange, "sent an API key that is not known");
            return Challenge.Deny(exchange, _challenge);
        }

        exchange.User = name;
        exchange.Credentials = Verified.Of(exchange) with { KeyName = name };
        return AccessResult.Allowed;
    }
}
