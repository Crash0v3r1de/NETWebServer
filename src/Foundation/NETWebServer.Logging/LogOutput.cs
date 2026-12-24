using System.Globalization;
using System.IO.Compression;

namespace NETWebServer.Logging;

/// <summary>Where log bytes end up. Used only by the log thread.</summary>
public abstract class LogOutput : IDisposable
{
    public abstract string Name { get; }

    public abstract void Write(ReadOnlySpan<byte> bytes);

    /// <summary>Closes and opens the file again, for outside log rotation tools.</summary>
    public virtual void Reopen()
    {
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
    }
}

/// <summary>Standard error, for running in the foreground.</summary>
public sealed class ConsoleLogOutput : LogOutput
{
    private readonly Stream _stream = Console.OpenStandardError();

    public override string Name => "stderr";

    public override void Write(ReadOnlySpan<byte> bytes)
    {
        _stream.Write(bytes);
        _stream.Flush();
    }
}

/// <summary>When a log file is replaced by a new one.</summary>
/// <param name="MaxBytes">Rotate before the file grows past this size. Zero means no size limit.</param>
/// <param name="Daily">Rotate when the local date changes.</param>
/// <param name="Keep">How many old files to keep.</param>
/// <param name="Compress">Compress old files with gzip.</param>
public sealed record LogRotation(long MaxBytes, bool Daily, int Keep, bool Compress);

/// <summary>A log file with built-in rotation.</summary>
public sealed class FileLogOutput : LogOutput
{
    private readonly LogRotation? _rotation;
    private readonly TimeProvider _time;
    private FileStream _stream;
    private long _length;
    private DateOnly _date;
    private Task _compression = Task.CompletedTask;

    /// <summary>Opens the file straight away, so that a wrong path is found at startup.</summary>
    public FileLogOutput(string path, LogRotation? rotation = null, TimeProvider? time = null)
    {
        Name = path;
        _rotation = rotation;
        _time = time ?? TimeProvider.System;
        _stream = Open();
    }

    public override string Name { get; }

    public override void Write(ReadOnlySpan<byte> bytes)
    {
        if (_rotation is not null && _length > 0
            && ((_rotation.MaxBytes > 0 && _length + bytes.Length > _rotation.MaxBytes)
                || (_rotation.Daily && Today() != _date)))
        {
            Rotate();
        }

        if (!_stream.CanWrite)
        {
            // An earlier rotation or reopen failed half way. Try again with each write.
            _stream = Open();
        }

        _stream.Write(bytes);
        _length += bytes.Length;
    }

    public override void Reopen()
    {
        _stream.Dispose();
        _stream = Open();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stream.Dispose();
            WaitForCompression();
        }
    }

    private FileStream Open()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.Append,
            Access = FileAccess.Write,
            Share = FileShare.ReadWrite | FileShare.Delete,
            BufferSize = 0,
        };
        if (!OperatingSystem.IsWindows())
        {
            // Logs contain addresses and URLs: not readable by everyone.
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        }

        var stream = new FileStream(Name, options);
        _length = stream.Length;
        _date = _length > 0
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(File.GetLastWriteTimeUtc(Name), _time.LocalTimeZone))
            : Today();
        return stream;
    }

    private DateOnly Today() => DateOnly.FromDateTime(_time.GetLocalNow().DateTime);

    private void Rotate()
    {
        // The previous file may still be compressing; its name must be free before files move.
        WaitForCompression();
        _stream.Dispose();
        try
        {
            for (int i = _rotation!.Keep; i >= 1; i--)
            {
                foreach (string suffix in (ReadOnlySpan<string>)["", ".gz"])
                {
                    string from = i == 1 ? Name + suffix : Old(i - 1) + suffix;
                    if (i == 1 && suffix.Length > 0)
                    {
                        continue;
                    }

                    if (File.Exists(from))
                    {
                        File.Delete(Old(i));
                        File.Delete(Old(i) + ".gz");
                        File.Move(from, Old(i) + suffix);
                    }
                }
            }

            if (_rotation.Keep == 0)
            {
                File.Delete(Name);
            }
        }
        finally
        {
            // Whatever happened to the old files, keep logging.
            _stream = Open();
        }

        if (_rotation.Compress && _rotation.Keep > 0)
        {
            string path = Old(1);
            _compression = Task.Run(() => Compress(path));
        }
    }

    private string Old(int index) => Name + "." + index.ToString(CultureInfo.InvariantCulture);

    private void WaitForCompression()
    {
        // Compress() handles its own errors, so this can only wait.
        _compression.Wait();
    }

    private static void Compress(string path)
    {
        string target = path + ".gz";
        try
        {
            using (FileStream source = File.OpenRead(path))
            {
                var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = File.GetUnixFileMode(path);
                }

                using var gzip = new GZipStream(new FileStream(target, options), CompressionLevel.Fastest);
                source.CopyTo(gzip);
            }

            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The uncompressed file is still there, so no log data is lost.
            try
            {
                File.Delete(target);
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
