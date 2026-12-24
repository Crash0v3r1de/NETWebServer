using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace NETWebServer.Platform;

/// <summary>Who can read a file that must stay secret.</summary>
public enum KeyExposure
{
    None,

    /// <summary>Every signed-in user of a Windows computer can read it, which is the default for new files in many places.</summary>
    LocalUsers,

    /// <summary>Everybody can read it.</summary>
    Everyone,
}

/// <summary>Checks the permissions of private keys.</summary>
public static class KeyFile
{
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The permissions cannot be read.</exception>
    public static KeyExposure ExposureOf(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return ExposureOnWindows(path);
        }

        return (File.GetUnixFileMode(path) & (UnixFileMode.OtherRead | UnixFileMode.OtherWrite)) != 0 ? KeyExposure.Everyone : KeyExposure.None;
    }

    [SupportedOSPlatform("windows")]
    private static KeyExposure ExposureOnWindows(string path)
    {
        var worst = KeyExposure.None;
        AuthorizationRuleCollection rules = new FileInfo(path).GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules)
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & FileSystemRights.ReadData) == 0)
            {
                continue;
            }

            var who = (SecurityIdentifier)rule.IdentityReference;
            if (who.IsWellKnown(WellKnownSidType.WorldSid) || who.IsWellKnown(WellKnownSidType.AnonymousSid) || who.IsWellKnown(WellKnownSidType.BuiltinGuestsSid))
            {
                return KeyExposure.Everyone;
            }

            if (who.IsWellKnown(WellKnownSidType.BuiltinUsersSid) || who.IsWellKnown(WellKnownSidType.AuthenticatedUserSid))
            {
                worst = KeyExposure.LocalUsers;
            }
        }

        return worst;
    }
}
