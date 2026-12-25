using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks.Sources;
using NETWebServer.Core;

namespace NETWebServer.Net;

/// <summary>Opens connections to other servers. A server that is down costs an error code, not an exception.</summary>
public static class Connector
{
    /// <summary>Connects, or returns the error and no socket. Taking too long gives <see cref="SocketError.TimedOut"/>.</summary>
    /// <param name="address">An IP address with a port, or the path of a local socket.</param>
    /// <param name="timers">Watches the time.</param>
    /// <param name="timeoutMs">How long the other side may take.</param>
    public static async ValueTask<(Socket? Socket, SocketError Error)> ConnectAsync(EndPoint address, TimerWheel timers, long timeoutMs)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(timers);
        Socket socket;
        try
        {
            socket = new Socket(address.AddressFamily, SocketType.Stream, address.AddressFamily == AddressFamily.Unix ? ProtocolType.Unspecified : ProtocolType.Tcp);
        }
        catch (SocketException e)
        {
            // For example because there are too many open files.
            return (null, e.SocketErrorCode);
        }

        using var attempt = new Attempt(socket) { RemoteEndPoint = address };
        var timer = new TimerNode(attempt);
        timers.Schedule(timer, timeoutMs);
        SocketError error = await attempt.ConnectAsync().ConfigureAwait(false);

        // When the timeout has begun, the socket is closed now or in a moment, whatever the result was.
        bool inTime = TimerWheel.Cancel(timer);
        timers.Remove(timer);
        if (error == SocketError.Success && inTime)
        {
            return (socket, SocketError.Success);
        }

        socket.Dispose();
        return (null, inTime ? error : SocketError.TimedOut);
    }

    private sealed class Attempt(Socket socket) : SocketAsyncEventArgs(true), IValueTaskSource<SocketError>, ITimeoutHandler
    {
        private ManualResetValueTaskSourceCore<SocketError> _source;

        public ValueTask<SocketError> ConnectAsync()
        {
            try
            {
                return socket.ConnectAsync(this) ? new ValueTask<SocketError>(this, _source.Version) : new ValueTask<SocketError>(SocketError);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
            {
                return new ValueTask<SocketError>((e as SocketException)?.SocketErrorCode ?? SocketError.OperationAborted);
            }
        }

        /// <summary>Closing the socket ends the attempt with an error.</summary>
        public void OnTimeout() => socket.Dispose();

        public SocketError GetResult(short token) => _source.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _source.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _source.OnCompleted(continuation, state, token, flags);

        protected override void OnCompleted(SocketAsyncEventArgs e) => _source.SetResult(SocketError);
    }
}
