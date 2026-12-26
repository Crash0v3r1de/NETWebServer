using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace NETWebServer.Platform;

/// <summary>Checks the permissions of private keys.</summary>
public static class KeyFile
{
    /// <summary>Whether every account of the computer can read a file that must stay secret.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The permissions cannot be read.</exception>
    public static bool IsReadableByAll(string path) => OperatingSystem.IsWindows()
        ? IsReadableByAllOnWindows(path)
        : (File.GetUnixFileMode(path) & (UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) != 0;

    [SupportedOSPlatform("windows")]
    private static bool IsReadableByAllOnWindows(string path)
    {
        // Programs may also write the general rights GENERIC_READ and GENERIC_ALL into a rule.
        const int Read = (int)FileSystemRights.ReadData | unchecked((int)0x80000000) | 0x10000000;

        // Groups that every account belongs to, or every one that signs in or comes over the network.
        WellKnownSidType[] everybody =
        [
            WellKnownSidType.WorldSid, WellKnownSidType.AnonymousSid, WellKnownSidType.AuthenticatedUserSid,
            WellKnownSidType.BuiltinUsersSid, WellKnownSidType.BuiltinGuestsSid,
            WellKnownSidType.InteractiveSid, WellKnownSidType.NetworkSid, WellKnownSidType.LocalSid,
            WellKnownSidType.AccountDomainUsersSid, WellKnownSidType.AccountDomainGuestsSid,
        ];
        AuthorizationRuleCollection rules = new FileInfo(path).GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType == AccessControlType.Allow && ((int)rule.FileSystemRights & Read) != 0
                && Array.Exists(everybody, ((SecurityIdentifier)rule.IdentityReference).IsWellKnown))
            {
                return true;
            }
        }

        return false;
    }
}
