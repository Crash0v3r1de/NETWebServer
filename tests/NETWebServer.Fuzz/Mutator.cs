namespace NETWebServer.Fuzz;

internal static class Mutator
{
    /// <summary>Pieces that parsers treat specially. Random bytes alone would rarely form them.</summary>
    private static readonly byte[][] Pieces =
    [
        "\r\n"u8.ToArray(), "\n"u8.ToArray(), "\r"u8.ToArray(), "\r\n\r\n"u8.ToArray(), " "u8.ToArray(), "\t"u8.ToArray(), ":"u8.ToArray(),
        "\0"u8.ToArray(), "Host: a\r\n"u8.ToArray(), "Content-Length: 5\r\n"u8.ToArray(), "Transfer-Encoding: chunked\r\n"u8.ToArray(),
        "Connection: close\r\n"u8.ToArray(), "Connection: keep-alive, "u8.ToArray(), "Expect: 100-continue\r\n"u8.ToArray(),
        "HTTP/1.1"u8.ToArray(), "HTTP/1.0"u8.ToArray(), "http://"u8.ToArray(), "https://a"u8.ToArray(), "CONNECT "u8.ToArray(), "OPTIONS * "u8.ToArray(),
        "[::1]"u8.ToArray(), ":80"u8.ToArray(), ","u8.ToArray(), ";"u8.ToArray(), "0\r\n\r\n"u8.ToArray(), "5\r\nhello\r\n"u8.ToArray(), "FFFFFFFFFFFFFFF"u8.ToArray(),
        "{"u8.ToArray(), "}"u8.ToArray(), "\""u8.ToArray(), "'"u8.ToArray(), "\\"u8.ToArray(), "#"u8.ToArray(), "${a}"u8.ToArray(), [0xFF], [0x80], [0xC3, 0xA9], [0xEF, 0xBB, 0xBF],
    ];

    public static byte[] Mutate(List<byte[]> queue, Random random, int maxLength)
    {
        var data = new List<byte>(queue[random.Next(queue.Count)]);
        for (int n = 1 << random.Next(5); n > 0; n--)
        {
            int at = random.Next(data.Count + 1);
            int length = Math.Min(random.Next(1, 1 << random.Next(1, 8)), data.Count - at);
            switch (random.Next(8))
            {
                case 0 when at < data.Count:
                    data[at] = (byte)random.Next(256);
                    break;
                case 1 when at < data.Count:
                    data[at] ^= (byte)(1 << random.Next(8));
                    break;
                case 2:
                    data.RemoveRange(at, length);
                    break;
                case 3:
                    data.InsertRange(random.Next(data.Count + 1), data.GetRange(at, length));
                    break;
                case 4:
                    // Join with another input that also reached something new.
                    byte[] other = queue[random.Next(queue.Count)];
                    data.RemoveRange(at, data.Count - at);
                    data.AddRange(other.AsSpan(random.Next(other.Length + 1)));
                    break;
                default:
                    data.InsertRange(at, Pieces[random.Next(Pieces.Length)]);
                    break;
            }
        }

        if (data.Count > maxLength)
        {
            data.RemoveRange(maxLength, data.Count - maxLength);
        }

        return [.. data];
    }
}
