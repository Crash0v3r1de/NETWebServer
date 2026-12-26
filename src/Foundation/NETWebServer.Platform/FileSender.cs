using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NETWebServer.Platform;

/// <summary>Sends files on Linux without copying them through this process.</summary>
public static partial class FileSender
{
    private const int BrokenPipe = 32;
    private const int ConnectionReset = 104;

    // MSG_DONTWAIT, MSG_NOSIGNAL and MSG_MORE: the start of the file shares a packet with what comes before it.
    private const int MoreFollows = 0x40 | 0x4000 | 0x8000;

    /// <summary>
    /// Sends some bytes and then part of a file, as far as the socket takes them now.
    /// </summary>
    /// <param name="socket">A connected socket that does not block, as after any asynchronous operation of .NET.</param>
    /// <param name="before">What to send first.</param>
    /// <param name="file">The open file. Its own position is neither used nor changed.</param>
    /// <param name="position">Where to start in the file.</param>
    /// <param name="count">How much of the file to send.</param>
    /// <returns>
    /// How many bytes were taken, of both together. Zero also if the file cannot be sent this way.
    /// A negative number if the connection is broken.
    /// </returns>
    public static int Send(SafeSocketHandle socket, ReadOnlySpan<byte> before, SafeFileHandle file, long position, int count)
    {
        int first = 0;
        if (!before.IsEmpty)
        {
            first = Result(Send(socket, before, before.Length, MoreFollows));
            if (first < before.Length)
            {
                return first;
            }
        }

        int second = Result(SendFile(socket, file, ref position, count));
        return second < 0 ? second : first + second;
    }

    private static int Result(nint sent)
    {
        if (sent >= 0)
        {
            return (int)sent;
        }

        // Every other error is about the file or an unusual file system. Reading it reports that.
        return Marshal.GetLastPInvokeError() is BrokenPipe or ConnectionReset ? -1 : 0;
    }

    [LibraryImport("libc", EntryPoint = "send", SetLastError = true)]
    private static partial nint Send(SafeSocketHandle socket, ReadOnlySpan<byte> data, nint length, int flags);

    [LibraryImport("libc", EntryPoint = "sendfile", SetLastError = true)]
    private static partial nint SendFile(SafeSocketHandle socket, SafeFileHandle file, ref long position, nint count);
}
