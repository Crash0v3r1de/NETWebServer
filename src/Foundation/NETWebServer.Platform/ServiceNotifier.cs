using System.Net.Sockets;
using System.Text;

namespace NETWebServer.Platform;

/// <summary>
/// Tells systemd about the server's state (<c>Type=notify</c>). Does nothing when the server was
/// not started by systemd.
/// </summary>
public sealed class ServiceNotifier
{
    private readonly string? _address = OperatingSystem.IsLinux() ? Environment.GetEnvironmentVariable("NOTIFY_SOCKET") : null;

    public void Ready() => Send("READY=1");

    public void Stopping() => Send("STOPPING=1");

    private void Send(string state)
    {
        if (string.IsNullOrEmpty(_address))
        {
            return;
        }

        try
        {
            // A leading @ means an abstract address, which starts with a NUL byte.
            string path = _address[0] == '@' ? "\0" + _address[1..] : _address;
            using var socket = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
            socket.SendTo(Encoding.UTF8.GetBytes(state), new UnixDomainSocketEndPoint(path));
        }
        catch (SocketException)
        {
            // systemd is not listening. The server can run without it.
        }
    }
}
