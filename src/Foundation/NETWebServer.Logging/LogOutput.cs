using System.Globalization;
using System.IO.Compression;
using NETWebServer.Platform;

namespace NETWebServer.Logging;

/// <summary>Where log bytes end up. Used only by the log thread.</summary>
public abstract class LogOutput : IDisposable
{
    public abstract string Name { get; }

    /// <summary>
    /// After <see cref="Write"/> threw: how many of its bytes were stored anyway. The caller
    /// continues from there, so that no entry is torn or written twice.
    /// </summary>
    public int Written { get; protected set; }

    /// <summary>Told about a problem that did not stop the write, such as a failed rotation.</summary>
    internal Action<Exception>? Problem { get; set; }

    public abstract void Write(ReadOnlySpan<byte> bytes);

    /// <summary>Closes and opens the file again, for outside log rotation tools.</summary>
    public virtual void Reopen()
    {
    }

    /// <summary>Changes the rotation. Outputs that are not files have none.</summary>
    public virtual void Rotate(LogRotation? rotation)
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
    private LogRotation? _rotation;
    private readonly TimeProvider _time;
    private FileStream _stream;
    private long _length;
    private DateOnly _date;
    private Task _compression = Task.CompletedTask;
    private long _rotateAgainAt;

    // The last write stored only a part, so the next one continues an entry.
    private bool _midEntry;

    // The file ends in the middle of an entry, because an earlier run was stopped there.
    private bool _tornEnd;

    /// <summary>Opens the file straight away, so that a wrong path is found at startup.</summary>
    public FileLogOutput(string path, LogRotation? rotation = null, TimeProvider? time = null)
    {
        Name = path;
        _rotation = rotation;
        _time = time ?? TimeProvider.System;
        _stream = Open();
        _tornEnd = EndsTorn();
    }

    public override string Name { get; }

    public override void Write(ReadOnlySpan<byte> bytes)
    {
        Written = 0;
        if (_rotation is not null && _length > 0 && !_midEntry
            && ((_rotation.MaxBytes > 0 && _length + bytes.Length > _rotation.MaxBytes)
                || (_rotation.Daily && Today() != _date)))
        {
            TryRotate();
        }

        if (_tornEnd)
        {
            // The first new entry must not join the old one.
            _stream.Write("\n"u8);
            _tornEnd = false;
        }

        // Read each time, because another program may have emptied the file.
        long before = _stream.CanSeek ? _stream.Length : 0;
        try
        {
            _stream.Write(bytes);
            Written = bytes.Length;
            _midEntry = false;
            _length = before + bytes.Length;
        }
        catch when (_stream.CanSeek)
        {
            Written = (int)Math.Clamp(_stream.Length - before, 0, bytes.Length);
            _midEntry |= Written > 0;
            throw;
        }
    }

    public override void Rotate(LogRotation? rotation) => _rotation = rotation;

    public override void Reopen()
    {
        // The new file first: if it cannot be opened, the old one stays in use.
        FileStream old = _stream;
        _stream = Open();
        _midEntry = false;
        old.Dispose();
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
        FileStream stream = AppendFile.Open(Name);
        _length = stream.CanSeek ? stream.Length : 0;
        _date = _length > 0
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(File.GetLastWriteTimeUtc(Name), _time.LocalTimeZone))
            : Today();
        return stream;
    }

    private bool EndsTorn()
    {
        if (!_stream.CanSeek || _length == 0)
        {
            return false;
        }

        try
        {
            using var file = new FileStream(Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            file.Seek(-1, SeekOrigin.End);
            return file.ReadByte() != '\n';
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not readable for this account. An empty line does no harm; a joined entry would.
            return true;
        }
    }

    private DateOnly Today() => DateOnly.FromDateTime(_time.GetLocalNow().DateTime);

    /// <summary>A failed rotation must never stop logging: the entries go to the current file, and it is tried again later.</summary>
    private void TryRotate()
    {
        if (_time.GetTimestamp() < _rotateAgainAt)
        {
            return;
        }

        try
        {
            Rotate();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _rotateAgainAt = _time.GetTimestamp() + 10 * _time.TimestampFrequency;
            Problem?.Invoke(new IOException($"rotation failed, logging continues in the current file: {e.Message}", e));
        }
    }

    private void Rotate()
    {
        // An earlier rotation may have stopped half way. No old file is given up for a second try.
        ShiftOldFiles();
        if (File.Exists(Name))
        {
            File.Move(Name, Aside);
        }

        Reopen();
        ShiftOldFiles();
    }

    /// <summary>The name of the current file while the older ones are moved out of the way.</summary>
    private string Aside => Name + ".rotating";

    private void ShiftOldFiles()
    {
        // The last file may still be compressing. It is deleted at the end of that, so no other
        // file may take its name before.
        WaitForCompression();
        if (!File.Exists(Aside))
        {
            return;
        }

        if (_rotation!.Keep == 0)
        {
            File.Delete(Aside);
            return;
        }

        // Only as far as the first free number, so that a repeated attempt does not push files out.
        int free = 1;
        while (free < _rotation.Keep && (File.Exists(Old(free)) || File.Exists(Old(free) + ".gz")))
        {
            free++;
        }

        File.Delete(Old(free));
        File.Delete(Old(free) + ".gz");
        for (int i = free; i > 1; i--)
        {
            foreach (string suffix in (ReadOnlySpan<string>)["", ".gz"])
            {
                if (File.Exists(Old(i - 1) + suffix))
                {
                    File.Move(Old(i - 1) + suffix, Old(i) + suffix);
                }
            }
        }

        File.Move(Aside, Old(1));
        if (_rotation.Compress)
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
