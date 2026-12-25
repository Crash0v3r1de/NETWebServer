using System.Net.Sockets;
using System.Text;
using NETWebServer.Logging;
using NETWebServer.Platform;

namespace NETWebServer.Server;

/// <summary>
/// Receives commands on a local socket. The client sends one line, which is one word except for <c>purge</c>. The answer is
/// <c>ok</c>, or <c>failed</c> and the reasons on the lines after it. It ends with an empty line, because
/// Windows does not always report the end of a connection that is closed right after sending.
/// </summary>
internal sealed class ControlServer : IDisposable
{
    public const string Ok = "ok";
    public const string Failed = "failed\n";
    public const string End = "\n\n";

    private const int MaxClients = 4;
    private const int MaxWordBytes = 64;
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    private readonly Socket _listener;
    private readonly Commands _commands;
    private readonly ErrorLog _log;
    private readonly SemaphoreSlim _places = new(MaxClients);
    private volatile bool _stopping;

    /// <exception cref="IOException">The socket cannot be created, or another server uses it.</exception>
    /// <exception cref="UnauthorizedAccessException">The account may not create it.</exception>
    public ControlServer(string path, Commands commands, ErrorLog log)
    {
        Path = path;
        _commands = commands;
        _log = log;
        _listener = LocalSocket.Listen(path);
        _ = Task.Run(AcceptAsync);
    }

    public string Path { get; }

    public void Dispose()
    {
        _stopping = true;

        // This also deletes the file.
        _listener.Dispose();
    }

    private async Task AcceptAsync()
    {
        while (!_stopping)
        {
            try
            {
                await _places.WaitAsync().ConfigureAwait(false);
                Socket client = await _listener.AcceptAsync().ConfigureAwait(false);
                _ = ServeAsync(client);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                if (_stopping)
                {
                    return;
                }

                _places.Release();
                _log.Write(LogLevel.Error, LogEvent.ControlFailed, "the control socket cannot accept a connection", e);
                await Task.Delay(1000).ConfigureAwait(false);
            }
        }
    }

    private async Task ServeAsync(Socket client)
    {
        try
        {
            using (client)
            {
                LocalPeer peer = LocalSocket.PeerOf(client);
                if (!peer.IsTrusted)
                {
                    _log.Write(LogLevel.Warning, LogEvent.ControlFailed, $"refused {peer.Description} on the control socket");
                    return;
                }

                string text = await ReadAsync(client).ConfigureAwait(false);
                var purge = PurgeRequest.Parse(text);
                ServerCommand command = ServerCommand.Purge;
                string answer = purge is not null || Commands.TryParse(text, out command)
                    ? await RunAsync(command, purge, peer.Description).ConfigureAwait(false)
                    : Failed + "unknown command";
                using var timeout = new CancellationTokenSource(Patience);
                ReadOnlyMemory<byte> bytes = Encoding.UTF8.GetBytes(answer + End);
                while (!bytes.IsEmpty)
                {
                    bytes = bytes[await client.SendAsync(bytes, timeout.Token).ConfigureAwait(false)..];
                }

                // The client has the answer when it closes. Closing first can reset the connection on
                // Windows, even after everything was sent, and then the client loses the answer.
                timeout.CancelAfter(TimeSpan.FromSeconds(1));
                byte[] rest = new byte[1024];
                while (await client.ReceiveAsync(rest, timeout.Token).ConfigureAwait(false) > 0)
                {
                }
            }
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The client is gone or too slow. A command it sent is still carried out.
        }
        finally
        {
            _places.Release();
        }
    }

    private static async Task<string> ReadAsync(Socket client)
    {
        using var timeout = new CancellationTokenSource(Patience);
        byte[] buffer = new byte[PurgeRequest.MaxBytes];
        int length = 0;
        while (length < buffer.Length)
        {
            int count = await client.ReceiveAsync(buffer.AsMemory(length), timeout.Token).ConfigureAwait(false);
            length += count;
            int end = buffer.AsSpan(0, length).IndexOf((byte)'\n');
            if (end >= 0)
            {
                return Encoding.UTF8.GetString(buffer, 0, end);
            }

            // Only a purge can be longer than one word. The rest of anything else is not worth waiting for.
            if (count == 0 || (length > MaxWordBytes && !buffer.AsSpan().StartsWith(Encoding.ASCII.GetBytes(PurgeRequest.Word))))
            {
                break;
            }
        }

        return "";
    }

    private async Task<string> RunAsync(ServerCommand command, PurgeRequest? purge, string source)
    {
        var done = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _commands.Add(new CommandRequest(command, "control socket, " + source, done.SetResult) { Purge = purge });
        string? problem = await done.Task.ConfigureAwait(false);
        // An empty line inside would look like the end.
        return problem is null ? Ok : Failed + string.Join('\n', problem.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }
}

/// <summary>The other end: <c>netwebserver -s</c>.</summary>
internal static class ControlClient
{
    /// <summary>Sends a command and waits for the result. Returns null if it worked, or else the reasons.</summary>
    public static string? Send(string path, string command)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(path));
            socket.Send(Encoding.UTF8.GetBytes(command + "\n"));
        }
        catch (SocketException e)
        {
            return $"cannot reach a running server at \"{path}\": {e.Message}";
        }

        var answer = new StringBuilder();
        byte[] buffer = new byte[4096];
        try
        {
            // A reload of a very large configuration may take a while, so there is no time limit.
            int count;
            while (!answer.ToString().EndsWith(ControlServer.End, StringComparison.Ordinal) && (count = socket.Receive(buffer)) > 0)
            {
                answer.Append(Encoding.UTF8.GetString(buffer, 0, count));
            }
        }
        catch (SocketException)
        {
            // Judged by what has arrived.
        }

        string text = answer.ToString().TrimEnd('\n');
        return text == ControlServer.Ok ? null
            : text.StartsWith(ControlServer.Failed, StringComparison.Ordinal) ? text[ControlServer.Failed.Length..]
            : "the server ended the connection without an answer";
    }
}
