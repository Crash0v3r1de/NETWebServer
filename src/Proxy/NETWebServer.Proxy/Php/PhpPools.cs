using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Principal;
using NETWebServer.Configuration;
using NETWebServer.Net;
using NETWebServer.Php.Contracts;
using NETWebServer.Platform;
using NETWebServer.Upstream;

namespace NETWebServer.Proxy;

/// <summary>The <c>php_pool</c> blocks of a configuration, as groups that <c>fastcgi_pass php:name</c> can use.</summary>
internal sealed class PhpPools : IConfigSettings
{
    public const string Prefix = "php:";

    /// <summary>Private keys that the configuration names. No pool may be able to read them.</summary>
    private readonly HashSet<string> _keys = [];

    public ConfigDocument? Document { get; set; }

    public IReadOnlyList<PhpPool> All { get; private set; } = [];

    public void InheritFrom(IConfigSettings? outer)
    {
    }

    public void AddKeys(IEnumerable<string> paths) => _keys.UnionWith(paths);

    public void Check(ConfigScope root, List<ConfigProblem> errors)
    {
        All = [.. PhpPool.ReadAll(root, Document!, errors).Values];
        foreach (PhpPool pool in All.Where(p => p.Mode == PhpMode.Managed))
        {
            CheckManaged(pool, errors);
        }
    }

    /// <summary>The group for a pool. Reports a problem and returns null if its address is not valid.</summary>
    public static GroupUse? ToGroup(PhpPool pool, List<ConfigProblem> errors)
    {
        string name = Prefix + pool.Name;
        if (pool.Mode == PhpMode.Standalone)
        {
            if (pool.Server is not { } server)
            {
                // Reported already.
                return null;
            }

            if (ProxyTarget.ParseServer(server, isSecure: false) is not { } target || (target.SocketPath is null && target.Port < 0))
            {
                errors.Add(new ConfigProblem(pool.Location, $"\"{server}\" is not an address; use \"host:port\" or \"unix:/path\""));
                return null;
            }

            EndPoint? address = target.SocketPath is { } path ? new UnixDomainSocketEndPoint(path) : ProxyTarget.TryParseAddress(target.Host, target.Port);
            return new GroupUse(new UpstreamSettings(name, [new UpstreamServer(server, address, target.Host, target.Port) { Resolver = new SystemResolver() }]));
        }

        // One PHP worker does one request at a time, so more connections could only wait inside
        // the system, where nobody counts them.
        EndPoint local = OperatingSystem.IsWindows() ? new PipeEndPoint(pool.Pipe, Owners(pool)) : new UnixDomainSocketEndPoint(pool.Socket);
        return new GroupUse(new UpstreamSettings(name, [new UpstreamServer(name, local, "", 0) { MaxConnections = pool.Workers, MaxFails = 0 }])
        {
            QueueLength = pool.Queue,
            QueueTimeout = pool.QueueTimeout,
            BusyStatus = 503,
        });
    }

    /// <summary>The accounts that may have created the pipes of a pool.</summary>
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<string> Owners(PhpPool pool)
    {
        if (pool.Mode == PhpMode.Development)
        {
            using var self = WindowsIdentity.GetCurrent();
            return [self.User!.Value];
        }

        return ServiceAccount.Find(pool.Account) is { } account ? [account.Value] : [];
    }

    /// <summary>
    /// A managed pool is only as good as the separation of its account, so the server does not
    /// start with a pool that is missing or could read a key.
    /// </summary>
    private void CheckManaged(PhpPool pool, List<ConfigProblem> errors)
    {
        string script = OperatingSystem.IsWindows() ? $@"tools\windows\New-PhpPool.ps1 -Name {pool.Name}" : $"tools/linux/new-php-pool.sh --name {pool.Name}";
        if (OperatingSystem.IsWindows())
        {
            ServiceSetup? setup = ServiceAccount.Read(pool.Service);
            if (setup is null)
            {
                Report($"has no service \"{pool.Service}\"; create it with {script}");
                return;
            }

            SecurityIdentifier? account = ServiceAccount.Find(setup.Account);
            if (account is null || account != ServiceAccount.Find(pool.Account))
            {
                Report($"has a service that runs as \"{setup.Account}\" instead of \"{pool.Account}\"; repair it with {script}");
                return;
            }

            if (setup.Privileges is null || setup.Privileges.Any(p => p is not ("SeChangeNotifyPrivilege" or "SeIncreaseWorkingSetPrivilege")))
            {
                Report($"has a service with more privileges than it needs, which attacks can use; repair it with {script}");
            }
        }

        if (OtherAccount.Find(pool.Account) is not { } other)
        {
            Report($"has no account \"{pool.Account}\"; create it with {script}");
            return;
        }

        foreach (string key in _keys)
        {
            try
            {
                if (other.CanRead(key))
                {
                    Report($"runs as \"{pool.Account}\", which can read the private key \"{key}\"; let only the web server and administrators read it");
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Report($"cannot be checked: {e.Message}");
            }
        }

        void Report(string message) => errors.Add(new ConfigProblem(pool.Location, $"php_pool \"{pool.Name}\" {message}"));
    }
}
