using System.Security.AccessControl;

namespace NETWebServer.Configuration;

/// <summary>Replaces configuration files so that a reader sees either the old or the new version, never a mix.</summary>
internal static class ConfigStore
{
    public const string BackupSuffix = ".bak";

    public static void Replace(string path, ReadOnlySpan<byte> content)
    {
        // Follow a link, as in sites-enabled layouts, so that the real file is replaced and not the link.
        path = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        string temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        bool exists = File.Exists(path);
        try
        {
            using (FileStream stream = CreateLike(path, exists, temporary))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            if (!exists)
            {
                File.Move(temporary, path);
            }
            else if (OperatingSystem.IsWindows())
            {
                File.Replace(temporary, path, path + BackupSuffix);
            }
            else
            {
                File.Copy(path, path + BackupSuffix, overwrite: true);
                File.Move(temporary, path, overwrite: true);
            }
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>The new file never has wider access than the old one, even for a moment.</summary>
    private static FileStream CreateLike(string path, bool exists, string temporary)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!exists)
            {
                return new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            }

            FileSecurity source = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
            var copy = new FileSecurity();
            copy.SetSecurityDescriptorSddlForm(source.GetSecurityDescriptorSddlForm(AccessControlSections.Access));
            return new FileInfo(temporary).Create(
                FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.Synchronize, FileShare.None, 4096, FileOptions.None, copy);
        }

        UnixFileMode mode = exists
            ? File.GetUnixFileMode(path)
            : UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        var stream = new FileStream(temporary, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = mode,
        });

        // The process umask may have removed bits when the file was created.
        File.SetUnixFileMode(stream.SafeFileHandle, mode);
        return stream;
    }
}
