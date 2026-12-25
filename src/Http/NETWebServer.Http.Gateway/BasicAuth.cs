using System.Buffers.Text;
using System.Text;
using NETWebServer.Configuration;
using NETWebServer.Protocols.Http1;

namespace NETWebServer.Http.Gateway;

/// <summary><c>auth_basic</c> and <c>auth_basic_user_file</c>.</summary>
internal sealed class BasicSettings : IConfigSettings
{
    /// <summary>Empty for "off".</summary>
    public string? Realm { get; set; }

    public Dictionary<string, PasswordHash>? Users { get; set; }

    public void InheritFrom(IConfigSettings? outer)
    {
        var from = (BasicSettings?)outer;
        Realm ??= from?.Realm;
        Users ??= from?.Users;
    }

    public static void LoadUsers(DirectiveContext context)
    {
        if (Challenge.ReadNames(context, "name:hash") is not { } lines)
        {
            return;
        }

        var users = new Dictionary<string, PasswordHash>(StringComparer.Ordinal);
        foreach ((int number, string name, string value) in lines)
        {
            if (PasswordHash.Parse(value, out string? problem) is not { } hash)
            {
                context.Error(0, $"line {number}, user \"{name}\": {problem}");
            }
            else if (!users.TryAdd(name, hash))
            {
                context.Error(0, $"line {number}: user \"{name}\" is there twice");
            }
        }

        if (users.Count == 0)
        {
            context.Error(0, "the file has no users");
        }

        context.Scope.Get<BasicSettings>().Users = users;
    }
}

internal sealed class BasicRule(BasicSettings settings) : IAccessRule, IServerResource
{
    /// <summary>Longer ones only cost time.</summary>
    private const int MaxPassword = 512;

    private const string GateName = "password gate";

    private readonly Dictionary<string, PasswordHash> _users = settings.Users!;
    private readonly PasswordHash _any = settings.Users!.Values.First();
    private readonly byte[] _challenge = Encoding.ASCII.GetBytes($"Basic realm=\"{settings.Realm}\", charset=\"UTF-8\"");
    private SharedResources? _shared;
    private PasswordGate? _gate;

    public void Activate(HttpServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _gate = services.Shared.Acquire(GateName, () => new PasswordGate());
        _shared = services.Shared;
    }

    public void Dispose()
    {
        _shared?.Release(GateName);
        _shared = null;
    }

    public async ValueTask<AccessResult> CheckAsync(HttpExchange exchange)
    {
        if (Read(exchange) is not ({ } user, { } password))
        {
            Challenge.LogMissing(exchange, "password");
            return Challenge.Deny(exchange, _challenge);
        }

        bool exists = _users.TryGetValue(user, out PasswordHash? hash);
        switch (await _gate!.CheckAsync(hash ?? _any, password, exists).ConfigureAwait(false))
        {
            case null:
                Challenge.LogDenied(exchange, "cannot be checked, because too many passwords are being checked");
                ErrorPages.Set(exchange, 503);
                return AccessResult.Denied;
            case false:
                // Not whether the user exists. The log is read by more people than the password file.
                Challenge.LogDenied(exchange, $"sent a wrong password for user \"{user}\" or a wrong name");
                return Challenge.Deny(exchange, _challenge);
            default:
                exchange.User = Encoding.UTF8.GetBytes(user);
                return AccessResult.Allowed;
        }
    }

    private static (string User, byte[] Password)? Read(HttpExchange exchange)
    {
        if (!exchange.TryGetHeader(KnownHeader.Authorization, out ReadOnlySpan<byte> value)
            || value.Length is < 7 or > 2048
            || !Ascii.EqualsIgnoreCase(value[..6], "basic "u8))
        {
            return null;
        }

        value = HttpSyntax.TrimWhitespace(value[6..]);
        byte[] text = new byte[Base64.GetMaxDecodedFromUtf8Length(value.Length)];
        if (Base64.DecodeFromUtf8(value, text, out _, out int length) != System.Buffers.OperationStatus.Done)
        {
            return null;
        }

        ReadOnlySpan<byte> pair = text.AsSpan(0, length);
        int colon = pair.IndexOf((byte)':');
        if (colon < 1 || pair.ContainsAnyInRange((byte)0, (byte)0x1f) || pair.Length - colon - 1 > MaxPassword)
        {
            return null;
        }

        return (Encoding.UTF8.GetString(pair[..colon]), pair[(colon + 1)..].ToArray());
    }
}
