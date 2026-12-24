using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NETWebServer.Platform;

namespace NETWebServer.Logging;

/// <summary>
/// Records who changed the server's state, one line each. A line is on the disk before
/// <see cref="Write"/> returns. Each line ends with a hash over itself and the line before, so a
/// changed, removed or added line can be found later with <see cref="AuditCheck"/>.
/// </summary>
/// <remarks>
/// The hashes have no secret. Somebody who can write the file can also write a new, valid chain.
/// Copy the lines, or at least the last hash, to another computer to rule that out.
/// </remarks>
public sealed class AuditLog : IDisposable
{
    private const int MaxDetailLength = 2000;
    private const int TailBytes = 64 * 1024;

    private readonly TimeProvider _time;
    private FileStream _stream;
    private AuditPosition _position;

    /// <exception cref="IOException">The file cannot be opened.</exception>
    /// <exception cref="UnauthorizedAccessException">The account may not open the file.</exception>
    public AuditLog(string path, TimeProvider? time = null)
    {
        Path = path;
        _time = time ?? TimeProvider.System;
        _position = ReadEnd(path, out bool torn);
        _stream = AppendFile.Open(path);
        if (torn)
        {
            _stream.Write("\n"u8);
        }
    }

    public string Path { get; }

    /// <summary>Writes one entry through to the disk.</summary>
    /// <param name="action">One word, such as <c>reload</c>.</param>
    /// <param name="succeeded">Whether it worked.</param>
    /// <param name="by">Who asked for it.</param>
    /// <param name="detail">More about it. Control characters and quotes are escaped.</param>
    /// <exception cref="IOException">The entry is not stored.</exception>
    public void Write(string action, bool succeeded, string by, string detail)
    {
        long number = _position.Number + 1;
        string text = string.Create(
            CultureInfo.InvariantCulture,
            $"{_time.GetUtcNow():yyyy-MM-ddTHH:mm:ss.fffZ} {number} {action} {(succeeded ? "ok" : "failed")} by=\"{Escape(by)}\" detail=\"{Escape(detail)}\"");
        byte[] hash = AuditCheck.HashOf(_position.Hash, text);
        _stream.Write(Encoding.UTF8.GetBytes($"{text}{AuditCheck.HashMark}{Convert.ToHexStringLower(hash)}\n"));
        _stream.Flush(flushToDisk: true);
        _position = new AuditPosition(number, hash);
    }

    /// <summary>Opens the file again after another program has moved it. The chain goes on in the new file.</summary>
    public void Reopen()
    {
        FileStream old = _stream;
        _stream = AppendFile.Open(Path);
        old.Dispose();
    }

    public void Dispose() => _stream.Dispose();

    private static string Escape(string text)
    {
        var result = new StringBuilder();
        foreach (char c in text.Length > MaxDetailLength ? text[..MaxDetailLength] : text)
        {
            if (char.IsControl(c) || c is '"' or '\\' or '\u2028' or '\u2029' || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.Surrogate)
            {
                result.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:X4}");
            }
            else
            {
                result.Append(c);
            }
        }

        return result.ToString();
    }

    /// <summary>Finds the last good line, so that a restart continues the chain.</summary>
    private static AuditPosition ReadEnd(string path, out bool torn)
    {
        torn = false;
        if (!File.Exists(path))
        {
            return AuditPosition.Start;
        }

        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        file.Seek(-Math.Min(file.Length, TailBytes), SeekOrigin.End);
        byte[] tail = new byte[Math.Min(file.Length, TailBytes)];
        file.ReadExactly(tail);
        torn = tail.Length > 0 && tail[^1] != '\n';
        foreach (string line in Encoding.UTF8.GetString(tail).Split('\n').Reverse())
        {
            if (AuditCheck.TryParse(line, out _, out AuditPosition position))
            {
                return position;
            }
        }

        return AuditPosition.Start;
    }
}

/// <summary>The number and the hash of a line.</summary>
public readonly record struct AuditPosition(long Number, byte[] Hash)
{
    /// <summary>The position before the first line of all.</summary>
    public static AuditPosition Start { get; } = new(0, new byte[SHA256.HashSizeInBytes]);
}

/// <summary>Checks audit files, oldest first.</summary>
public sealed class AuditCheck
{
    internal const string HashMark = " hash=";

    private AuditPosition? _last;

    /// <summary>Lines that are intact and follow the line before them.</summary>
    public int Good { get; private set; }

    /// <summary>
    /// Checks the next file and returns what is wrong with it. A first file that does not begin at
    /// number 1 is accepted, because its older part may have been archived.
    /// </summary>
    public IReadOnlyList<string> Read(string path)
    {
        var problems = new List<string>();
        int row = 0;
        foreach (string line in File.ReadLines(path))
        {
            row++;
            if (!TryParse(line, out string text, out AuditPosition position))
            {
                problems.Add($"{path}:{row}: not a complete entry");
                continue;
            }

            AuditPosition before = _last ?? AuditPosition.Start;
            bool follows = position.Number == before.Number + 1 && HashOf(before.Hash, text).AsSpan().SequenceEqual(position.Hash);
            if (follows)
            {
                Good++;
            }
            else if (_last is null && position.Number > 1)
            {
                Good++;
            }
            else
            {
                problems.Add($"{path}:{row}: entry {position.Number} was changed, or does not follow entry {before.Number}");
            }

            _last = position;
        }

        return problems;
    }

    internal static byte[] HashOf(byte[] before, string text)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(before);
        hash.AppendData(Encoding.UTF8.GetBytes(text));
        return hash.GetHashAndReset();
    }

    internal static bool TryParse(string line, out string text, out AuditPosition position)
    {
        int mark = line.LastIndexOf(HashMark, StringComparison.Ordinal);
        text = mark < 0 ? "" : line[..mark];
        string hex = mark < 0 ? "" : line[(mark + HashMark.Length)..];
        string[] words = text.Split(' ', 3);
        bool ok = hex.Length == 2 * SHA256.HashSizeInBytes && hex.All(char.IsAsciiHexDigitLower) && words.Length == 3
            && long.TryParse(words[1], NumberStyles.None, CultureInfo.InvariantCulture, out _);
        position = ok ? new AuditPosition(long.Parse(words[1], CultureInfo.InvariantCulture), Convert.FromHexString(hex)) : default;
        return ok;
    }
}
