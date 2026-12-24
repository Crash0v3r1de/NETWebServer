namespace NETWebServer.Protocols.Http1;

/// <summary>The status line of a response.</summary>
public static class StatusLine
{
    public const int MaxLength = 64;

    /// <summary>The complete line for common codes, or a line without a reason for the rest.</summary>
    public static int Write(Span<byte> destination, int status)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(status, 100);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(status, 999);
        "HTTP/1.1 "u8.CopyTo(destination);
        destination[9] = (byte)('0' + status / 100);
        destination[10] = (byte)('0' + status / 10 % 10);
        destination[11] = (byte)('0' + status % 10);

        // The space after the code is required even when there is no reason.
        destination[12] = (byte)' ';
        ReadOnlySpan<byte> reason = Reason(status);
        reason.CopyTo(destination[13..]);
        "\r\n"u8.CopyTo(destination[(13 + reason.Length)..]);
        return 15 + reason.Length;
    }

    public static ReadOnlySpan<byte> Reason(int status) => status switch
    {
        100 => "Continue"u8,
        101 => "Switching Protocols"u8,
        200 => "OK"u8,
        201 => "Created"u8,
        202 => "Accepted"u8,
        204 => "No Content"u8,
        206 => "Partial Content"u8,
        301 => "Moved Permanently"u8,
        302 => "Found"u8,
        303 => "See Other"u8,
        304 => "Not Modified"u8,
        307 => "Temporary Redirect"u8,
        308 => "Permanent Redirect"u8,
        400 => "Bad Request"u8,
        401 => "Unauthorized"u8,
        403 => "Forbidden"u8,
        404 => "Not Found"u8,
        405 => "Method Not Allowed"u8,
        408 => "Request Timeout"u8,
        409 => "Conflict"u8,
        411 => "Length Required"u8,
        412 => "Precondition Failed"u8,
        413 => "Content Too Large"u8,
        414 => "URI Too Long"u8,
        415 => "Unsupported Media Type"u8,
        416 => "Range Not Satisfiable"u8,
        417 => "Expectation Failed"u8,
        421 => "Misdirected Request"u8,
        426 => "Upgrade Required"u8,
        429 => "Too Many Requests"u8,
        431 => "Request Header Fields Too Large"u8,
        500 => "Internal Server Error"u8,
        501 => "Not Implemented"u8,
        502 => "Bad Gateway"u8,
        503 => "Service Unavailable"u8,
        504 => "Gateway Timeout"u8,
        505 => "HTTP Version Not Supported"u8,
        _ => default,
    };
}
