using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using NETWebServer.Core;

namespace NETWebServer.Http.StaticFiles;

/// <summary>The page that <c>autoindex</c> shows.</summary>
internal static class DirectoryListing
{
    /// <summary>One request must not make the server read an endless directory.</summary>
    private const int MaxEntries = 10_000;

    public static void Set(HttpExchange exchange, string directory, StaticSettings settings)
    {
        List<FileSystemInfo> entries;
        try
        {
            entries = [.. new DirectoryInfo(directory)
                .EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System })
                .Where(e => settings.Locator.NameOf(directory, Encoding.UTF8.GetBytes("/" + e.Name)) is not null)
                .Take(MaxEntries)
                .OrderBy(e => e is FileInfo)
                .ThenBy(e => e.Name, StringComparer.Ordinal)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ErrorPages.Set(exchange, 403);
            return;
        }

        bool json = settings.AutoIndexJson == true;
        byte[] body = json ? Json(entries) : Html(Encoding.UTF8.GetString(exchange.Path), entries, settings.AutoIndexExactSize == true);
        exchange.SetResponse(200, json ? "application/json"u8.ToArray() : "text/html; charset=utf-8"u8.ToArray(), body);
    }

    private static byte[] Html(string path, List<FileSystemInfo> entries, bool exactSize)
    {
        string title = WebUtility.HtmlEncode($"Index of {path}");
        var page = new StringBuilder($"<!DOCTYPE html>\n<html><head><title>{title}</title></head><body><h1>{title}</h1><hr><pre>");
        if (path != "/")
        {
            page.Append("<a href=\"../\">../</a>\n");
        }

        foreach (FileSystemInfo entry in entries)
        {
            bool isFile = entry is FileInfo;
            string name = isFile ? entry.Name : entry.Name + "/";

            // "./" keeps a name with a colon from being read as an address.
            page.Append(CultureInfo.InvariantCulture, $"<a href=\"./{Escape(name)}\">{WebUtility.HtmlEncode(name)}</a>");
            page.Append(' ', Math.Max(1, 52 - name.Length));
            page.Append(CultureInfo.InvariantCulture, $"{entry.LastWriteTimeUtc:dd-MMM-yyyy HH:mm} {(entry is FileInfo file ? Size(LengthOf(file), exactSize) : "-"),19}\n");
        }

        return Encoding.UTF8.GetBytes(page.Append("</pre><hr></body></html>\n").ToString());
    }

    private static byte[] Json(List<FileSystemInfo> entries)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (FileSystemInfo entry in entries)
            {
                writer.WriteStartObject();
                writer.WriteString("name", entry.Name);
                writer.WriteString("type", entry is FileInfo ? "file" : "directory");
                writer.WriteString("mtime", entry.LastWriteTimeUtc.ToString("R", CultureInfo.InvariantCulture));
                if (entry is FileInfo file)
                {
                    writer.WriteNumber("size", LengthOf(file));
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return stream.ToArray();
    }

    private static long LengthOf(FileInfo file)
    {
        try
        {
            return file.Length;
        }
        catch (IOException)
        {
            // Deleted since the directory was read, or a link to nothing.
            return 0;
        }
    }

    private static string Size(long bytes, bool exact) =>
        exact || bytes < 1024 ? bytes.ToString(CultureInfo.InvariantCulture)
        : bytes < 1 << 20 ? $"{(bytes + 512) >> 10}K"
        : bytes < 1 << 30 ? $"{(bytes + (1 << 19)) >> 20}M"
        : $"{(bytes + (1 << 29)) >> 30}G";

    private static string Escape(string name)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name);
        byte[] buffer = new byte[bytes.Length * 3];
        var writer = new ByteWriter(buffer);
        UriText.Escape(ref writer, bytes, UriEscaping.Path);

        // The path rules allow these two, but in an attribute they need care.
        return Encoding.ASCII.GetString(writer.Written).Replace("&", "&amp;", StringComparison.Ordinal).Replace("'", "%27", StringComparison.Ordinal);
    }
}
