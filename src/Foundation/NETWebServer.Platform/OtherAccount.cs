using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace NETWebServer.Platform;

/// <summary>Another account of this computer, for the question what it can read.</summary>
public sealed partial class OtherAccount
{
    private const int CurrentFolder = -100;
    private const uint OwnerAndMode = 0x2 | 0x8 | 0x10;

    // Windows: the account and the groups that every service is in. Linux: numbers.
    private readonly HashSet<string> _identities = [];
    private uint _user;
    private readonly HashSet<uint> _groups = [];

    private OtherAccount(string name) => Name = name;

    public string Name { get; }

    /// <summary>Finds an account. Returns null if it does not exist.</summary>
    public static OtherAccount? Find(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return OperatingSystem.IsWindows() ? FindOnWindows(name) : FindOnUnix(name);
    }

    /// <summary>
    /// Whether the permissions of the file let the account read it. The folders above are not
    /// looked at, and neither are extended access lists on Linux.
    /// </summary>
    /// <exception cref="IOException">The permissions cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The permissions cannot be read.</exception>
    public bool CanRead(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return OperatingSystem.IsWindows() ? CanReadOnWindows(path) : CanReadOnUnix(path);
    }

    [SupportedOSPlatform("windows")]
    private static OtherAccount? FindOnWindows(string name)
    {
        if (ServiceAccount.Find(name) is not { } sid)
        {
            return null;
        }

        var account = new OtherAccount(name);
        account._identities.Add(sid.Value);
        foreach (WellKnownSidType group in (ReadOnlySpan<WellKnownSidType>)
        [
            WellKnownSidType.WorldSid, WellKnownSidType.AuthenticatedUserSid, WellKnownSidType.BuiltinUsersSid,
            WellKnownSidType.ServiceSid, WellKnownSidType.LocalSid, WellKnownSidType.AnonymousSid,
        ])
        {
            account._identities.Add(new SecurityIdentifier(group, null).Value);
        }

        // "ALL SERVICES", and the console sign-in that services count as.
        account._identities.Add("S-1-5-80-0");
        account._identities.Add("S-1-2-1");
        return account;
    }

    [SupportedOSPlatform("windows")]
    private bool CanReadOnWindows(string path)
    {
        FileSecurity security = new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        if (security.GetOwner(typeof(SecurityIdentifier)) is { } owner && _identities.Contains(owner.Value))
        {
            // An owner can change the permissions.
            return true;
        }

        foreach (FileSystemAccessRule rule in security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)))
        {
            // Rules that take rights away are not considered: they are rare, and a warning too many is the safer mistake.
            const FileSystemRights Reads = FileSystemRights.ReadData | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;
            bool generic = ((uint)rule.FileSystemRights & 0x90000000) != 0;
            if (rule.AccessControlType == AccessControlType.Allow && !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)
                && (generic || (rule.FileSystemRights & Reads) != 0) && _identities.Contains(rule.IdentityReference.Value))
            {
                return true;
            }
        }

        return false;
    }

    private static OtherAccount? FindOnUnix(string name)
    {
        // Pool accounts are made on this computer, so they are in these files.
        string[]? user = File.ReadLines("/etc/passwd").Select(l => l.Split(':')).FirstOrDefault(f => f.Length > 3 && f[0] == name);
        if (user is null)
        {
            return null;
        }

        var account = new OtherAccount(name) { _user = uint.Parse(user[2], CultureInfo.InvariantCulture) };
        account._groups.Add(uint.Parse(user[3], CultureInfo.InvariantCulture));
        foreach (string[] group in File.ReadLines("/etc/group").Select(l => l.Split(':')))
        {
            if (group.Length > 3 && group[3].Split(',').Contains(name))
            {
                account._groups.Add(uint.Parse(group[2], CultureInfo.InvariantCulture));
            }
        }

        return account;
    }

    private bool CanReadOnUnix(string path)
    {
        Span<byte> facts = stackalloc byte[256];
        if (StatX(CurrentFolder, path, 0, OwnerAndMode, ref facts[0]) != 0)
        {
            throw new IOException($"cannot read the permissions of \"{path}\": {Marshal.GetLastPInvokeErrorMessage()}");
        }

        // struct statx: owner at 20, group at 24, mode at 28.
        uint owner = BitConverter.ToUInt32(facts[20..]);
        uint group = BitConverter.ToUInt32(facts[24..]);
        var mode = (UnixFileMode)(BitConverter.ToUInt16(facts[28..]) & 0xFFF);
        return _user == 0 || owner == _user
            || (_groups.Contains(group) ? mode.HasFlag(UnixFileMode.GroupRead) : mode.HasFlag(UnixFileMode.OtherRead));
    }

    [LibraryImport("libc", EntryPoint = "statx", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int StatX(int folder, string path, int flags, uint mask, ref byte facts);
}
