using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace NETWebServer.Platform;

/// <summary>Who is at the other end of a local socket.</summary>
/// <param name="IsTrusted">Whether it is this account or the administrator.</param>
/// <param name="Description">For logs.</param>
public readonly record struct LocalPeer(bool IsTrusted, string Description);

/// <summary>Unix domain sockets that only this account and administrators can use. They work on Windows too.</summary>
public static partial class LocalSocket
{
    /// <summary>The system's limit, without the final zero byte.</summary>
    public const int MaxPathBytes = 107;

    private const int SolSocket = 1;
    private const int SoPeerCredentials = 17;
    private const int GetPeerProcessId = 0x58000100;

    /// <summary>Creates the socket file and listens on it. A file left behind by a crash is replaced.</summary>
    /// <exception cref="IOException">Another process listens there, or the file cannot be created.</exception>
    /// <exception cref="UnauthorizedAccessException">The account may not create the file.</exception>
    /// <param name="path">Where the file goes. Its directory is created if needed.</param>
    /// <param name="forGroup">Whether the group of this account may connect too. Linux only.</param>
    /// <param name="backlog">How many connections may wait to be accepted.</param>
    public static Socket Listen(string path, bool forGroup = false, int backlog = 8)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory))
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(directory);
            }
            else
            {
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        RemoveLeftover(path);
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Bind(new UnixDomainSocketEndPoint(path));

            // Nobody can connect before Listen, so there is no moment with the wrong permissions.
            Restrict(path, forGroup);
            socket.Listen(backlog);
            return socket;
        }
        catch (SocketException e)
        {
            socket.Dispose();
            throw new IOException($"cannot listen on \"{path}\": {e.Message}", e);
        }
        catch
        {
            socket.Dispose();
            File.Delete(path);
            throw;
        }
    }

    public static LocalPeer PeerOf(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (OperatingSystem.IsWindows())
        {
            // The permissions of the file have decided already. Windows can name only the process.
            byte[] process = new byte[4];
            try
            {
                socket.IOControl(GetPeerProcessId, null, process);
                return new LocalPeer(true, $"process {BinaryPrimitives.ReadUInt32LittleEndian(process)}");
            }
            catch (SocketException)
            {
                return new LocalPeer(true, "an unknown process");
            }
        }

        // struct ucred: process, user and group, 32 bits each. The kernel fills it in, not the client.
        Span<byte> credentials = stackalloc byte[12];
        socket.GetRawSocketOption(SolSocket, SoPeerCredentials, credentials);
        uint user = BitConverter.ToUInt32(credentials[4..]);
        return new LocalPeer(user == 0 || user == EffectiveUser(), $"user {user}, process {BitConverter.ToInt32(credentials)}");
    }

    private static void RemoveLeftover(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        if (new FileInfo(path).Length > 0)
        {
            throw new IOException($"\"{path}\" exists and is not a socket");
        }

        using (var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            try
            {
                probe.Connect(new UnixDomainSocketEndPoint(path));
                throw new IOException($"another server is already using \"{path}\"");
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AccessDenied)
            {
                throw new UnauthorizedAccessException($"\"{path}\" belongs to another account");
            }
            catch (SocketException)
            {
                // Nobody listens.
            }
        }

        File.Delete(path);
    }

    private static void Restrict(string path, bool forGroup)
    {
        if (OperatingSystem.IsWindows())
        {
            RestrictOnWindows(path);
        }
        else
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | (forGroup ? UnixFileMode.GroupRead | UnixFileMode.GroupWrite : 0));
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictOnWindows(string path)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        using var self = WindowsIdentity.GetCurrent();
        foreach (SecurityIdentifier who in (ReadOnlySpan<SecurityIdentifier>)
        [
            self.User!,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        ])
        {
            security.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        new FileInfo(path).SetAccessControl(security);
    }

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint EffectiveUser();
}
