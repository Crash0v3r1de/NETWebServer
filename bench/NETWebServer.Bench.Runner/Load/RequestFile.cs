using System.Text;

namespace NETWebServer.Bench.Runner.Load;

/// <summary>A request as text: a request line, then headers. The Host header is added when it is sent.</summary>
internal sealed record RequestFile(string Method, string Path, IReadOnlyList<(string Name, string Value)> Headers)
{
    /// <exception cref="InvalidDataException">The file is not a request.</exception>
    public static RequestFile Load(string path)
    {
        string[] lines = [.. File.ReadAllLines(path).Where(l => l.Length > 0)];
        if (lines.Length == 0 || lines[0].Split(' ') is not [string method, ['/', ..] target, "HTTP/1.1"])
        {
            throw new InvalidDataException("the first line must be like \"GET /path HTTP/1.1\"");
        }

        var headers = new List<(string, string)>();
        foreach (string line in lines[1..])
        {
            int colon = line.IndexOf(':', StringComparison.Ordinal);
            string name = colon > 0 ? line[..colon] : throw new InvalidDataException($"\"{line}\" is not a header");
            if (name.ToLowerInvariant() is "host" or "content-length" or "transfer-encoding" or "connection")
            {
                throw new InvalidDataException($"\"{name}\" is set by the load tool and must not be in the file");
            }

            headers.Add((name, line[(colon + 1)..].Trim()));
        }

        return new RequestFile(method, target, headers);
    }

    /// <summary>The complete request, with an optional body of one repeated byte.</summary>
    public byte[] ToBytes(string host, int bodyBytes = 0, bool chunked = false, bool close = false)
    {
        var head = new StringBuilder($"{Method} {Path} HTTP/1.1\r\nHost: {host}\r\n");
        foreach ((string name, string value) in Headers)
        {
            head.Append($"{name}: {value}\r\n");
        }

        head.Append(close ? "Connection: close\r\n" : "");
        if (bodyBytes == 0)
        {
            return Encoding.ASCII.GetBytes(head.Append("\r\n").ToString());
        }

        head.Append(chunked ? "Transfer-Encoding: chunked\r\n\r\n" : $"Content-Length: {bodyBytes}\r\n\r\n");
        using var request = new MemoryStream();
        request.Write(Encoding.ASCII.GetBytes(head.ToString()));
        if (!chunked)
        {
            request.Write(Body(bodyBytes));
            return request.ToArray();
        }

        const int ChunkSize = 16 * 1024;
        for (int left = bodyBytes; left > 0; left -= ChunkSize)
        {
            int size = Math.Min(left, ChunkSize);
            request.Write(Encoding.ASCII.GetBytes($"{size:x}\r\n"));
            request.Write(Body(size));
            request.Write("\r\n"u8);
        }

        request.Write("0\r\n\r\n"u8);
        return request.ToArray();
    }

    public static byte[] Body(int length)
    {
        byte[] body = new byte[length];
        Array.Fill(body, (byte)'x');
        return body;
    }
}
