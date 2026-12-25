using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace NETWebServer.Platform;

/// <summary>How a Windows service is set up.</summary>
/// <param name="Account">The account it runs as.</param>
/// <param name="Program">Its command line.</param>
/// <param name="Privileges">The privileges it asked for, or null if it did not limit them.</param>
public sealed record ServiceSetup(string Account, string Program, IReadOnlyList<string>? Privileges);

/// <summary>Accounts that Windows makes for services: <c>NT SERVICE\name</c>.</summary>
[SupportedOSPlatform("windows")]
public static partial class ServiceAccount
{
    private const uint Connect = 0x1;
    private const uint QueryConfig = 0x1;
    private const uint RequiredPrivileges = 6;
    private const int MaxSetupBytes = 8 * 1024;

    /// <summary>The account of the service with this name, whether the service exists or not.</summary>
    public static SecurityIdentifier SidOf(string service)
    {
        ArgumentException.ThrowIfNullOrEmpty(service);

        // This is how Windows makes it. Nothing here depends on the strength of the hash.
#pragma warning disable CA5350
        byte[] hash = SHA1.HashData(Encoding.Unicode.GetBytes(service.ToUpperInvariant()));
#pragma warning restore CA5350
        var text = new StringBuilder("S-1-5-80");
        for (int i = 0; i < hash.Length; i += 4)
        {
            text.Append(CultureInfo.InvariantCulture, $"-{BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(i))}");
        }

        return new SecurityIdentifier(text.ToString());
    }

    /// <summary>The identifier of an account, or null if there is no such account.</summary>
    public static SecurityIdentifier? Find(string account)
    {
        ArgumentException.ThrowIfNullOrEmpty(account);
        const string Virtual = @"NT SERVICE\";
        if (account.StartsWith(Virtual, StringComparison.OrdinalIgnoreCase))
        {
            return SidOf(account[Virtual.Length..]);
        }

        try
        {
            string name = account.StartsWith(@".\", StringComparison.Ordinal) ? $@"{Environment.MachineName}\{account[2..]}" : account;
            return (SecurityIdentifier)new NTAccount(name).Translate(typeof(SecurityIdentifier));
        }
        catch (Exception e) when (e is IdentityNotMappedException or SystemException)
        {
            return null;
        }
    }

    /// <summary>Reads how a service is set up. Null if there is no such service.</summary>
    public static ServiceSetup? Read(string service)
    {
        nint manager = OpenSCManager(null, null, Connect);
        nint handle = manager == 0 ? 0 : OpenService(manager, service, QueryConfig);
        nint memory = Marshal.AllocHGlobal(MaxSetupBytes);
        try
        {
            if (handle == 0 || !QueryServiceConfig(handle, memory, MaxSetupBytes, out _))
            {
                return null;
            }

            Setup setup = Marshal.PtrToStructure<Setup>(memory);
            string account = Marshal.PtrToStringUni(setup.Account) ?? "";
            string program = Marshal.PtrToStringUni(setup.Program) ?? "";
            return new ServiceSetup(account, program, QueryServiceConfig2(handle, RequiredPrivileges, memory, MaxSetupBytes, out _) ? ReadList(Marshal.ReadIntPtr(memory)) : null);
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
            _ = handle != 0 && CloseServiceHandle(handle);
            _ = manager != 0 && CloseServiceHandle(manager);
        }
    }

    /// <summary>Reads texts that follow each other, up to an empty one.</summary>
    private static List<string>? ReadList(nint texts)
    {
        if (texts == 0)
        {
            return null;
        }

        var all = new List<string>();
        while (Marshal.PtrToStringUni(texts) is { Length: > 0 } text)
        {
            all.Add(text);
            texts += (text.Length + 1) * sizeof(char);
        }

        return all;
    }

    [LibraryImport("advapi32.dll", EntryPoint = "OpenSCManagerW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenSCManager(string? machine, string? database, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "OpenServiceW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenService(nint manager, string name, uint access);

    [LibraryImport("advapi32.dll", EntryPoint = "QueryServiceConfigW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceConfig(nint service, nint memory, uint size, out uint needed);

    [LibraryImport("advapi32.dll", EntryPoint = "QueryServiceConfig2W")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryServiceConfig2(nint service, uint kind, nint memory, uint size, out uint needed);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseServiceHandle(nint handle);

    /// <summary>QUERY_SERVICE_CONFIGW.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct Setup
    {
        public uint Type;
        public uint StartType;
        public uint ErrorControl;
        public nint Program;
        public nint LoadGroup;
        public uint Tag;
        public nint Dependencies;
        public nint Account;
        public nint DisplayName;
    }
}
