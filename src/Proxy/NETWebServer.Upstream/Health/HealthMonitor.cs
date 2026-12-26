using System.Net;
using System.Text;
using NETWebServer.Core;

namespace NETWebServer.Upstream;

/// <summary>Checks the servers of one group, each at its own pace, for as long as the group exists.</summary>
internal sealed class HealthMonitor(UpstreamGroup group, HealthCheckSettings settings) : IDisposable
{
    /// <summary>What a rule sees of a body. Health pages are short.</summary>
    private const int MaxBodyBytes = 64 * 1024;

    private const int MaxHeadBytes = 16 * 1024;

    private readonly UpstreamGroup _group = group;
    private readonly HealthCheckSettings _settings = settings;
    private readonly Lock _lock = new();
    private readonly Dictionary<Peer, Watch> _watches = [];
    private bool _disposed;

    /// <summary>Starts with new servers and stops with those that are gone.</summary>
    public void SetPeers(IReadOnlyList<Peer> peers)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            foreach (Peer gone in _watches.Keys.Except(peers).ToList())
            {
                _watches.Remove(gone, out Watch? watch);
                watch!.Stop();
            }

            foreach (Peer peer in peers.Where(p => !p.Server.IsDown && !_watches.ContainsKey(p)))
            {
                var watch = new Watch(this, peer);
                _watches.Add(peer, watch);
                watch.Start();
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            foreach (Watch watch in _watches.Values)
            {
                watch.Stop();
            }

            _watches.Clear();
        }
    }

    /// <summary>One check after another for one server.</summary>
    private sealed class Watch : ITimeoutHandler
    {
        private readonly HealthMonitor _owner;
        private readonly Peer _peer;
        private readonly TimerNode _timer;
        private readonly Lock _lock = new();
        private UpstreamConnection? _connection;
        private bool _stopped;

        public Watch(HealthMonitor owner, Peer peer)
        {
            _owner = owner;
            _peer = peer;
            _timer = new TimerNode(this);
        }

        private HealthCheckSettings Settings => _owner._settings;

        private UpstreamServices Services => _owner._group.Services;

        public void Start() => _ = Task.Run(RunAsync);

        public void Stop()
        {
            lock (_lock)
            {
                _stopped = true;
                _connection?.Abort();
            }

            Services.Timers.Remove(_timer);
        }

        void ITimeoutHandler.OnTimeout() => Start();

        private async Task RunAsync()
        {
            string? problem;
            try
            {
                problem = await CheckAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Checking must go on, whatever a server answers.
                problem = e.Message;
            }

            lock (_lock)
            {
                if (_stopped)
                {
                    return;
                }
            }

            _owner._group.Report(_peer, problem);
            long wait = (long)Settings.Interval.TotalMilliseconds + Random.Shared.NextInt64((long)Settings.Jitter.TotalMilliseconds + 1);
            lock (_lock)
            {
                if (!_stopped)
                {
                    Services.Timers.Schedule(_timer, wait);
                }
            }
        }

        /// <summary>Returns null if the server is well, or what is wrong.</summary>
        private async Task<string?> CheckAsync()
        {
            long end = Environment.TickCount64 + (long)Settings.Timeout.TotalMilliseconds;
            EndPoint address = Settings.Port > 0 && _peer.Address is IPEndPoint ip ? new IPEndPoint(ip.Address, Settings.Port) : _peer.Address;
            string host = Settings.Host ?? (_peer.Server.Host.Length > 0 ? _peer.Server.Host : "localhost");
            ConnectResult opened = await UpstreamConnection.OpenAsync(
                _peer, Services, Settings.Tls, Settings.Tls is null ? "" : host.Trim('[', ']'), Left(end), Settings.GrpcService is null ? null : Http2Client.Wrap, address).ConfigureAwait(false);
            if (opened.Connection is not { } connection)
            {
                // After a shortage on this machine nothing is known about the server.
                return !opened.Problem.IsServersFault() && _peer.IsHealthy ? null : opened.Reason;
            }

            try
            {
                lock (_lock)
                {
                    if (_stopped)
                    {
                        return null;
                    }

                    _connection = connection;
                }

                return Settings.GrpcService is { } service ? await AskGrpcAsync(connection, host, service, end).ConfigureAwait(false)
                    : Settings.Uri is null ? null
                    : await AskAsync(connection, host, end).ConfigureAwait(false);
            }
            finally
            {
                lock (_lock)
                {
                    _connection = null;
                }

                connection.Dispose();
            }
        }

        private async Task<string?> AskAsync(UpstreamConnection connection, string host, long end)
        {
            byte[] request = Encoding.UTF8.GetBytes($"GET {Settings.Uri} HTTP/1.1\r\nHost: {host}\r\nUser-Agent: NETWebServer (health check)\r\nConnection: close\r\n\r\n");
            await connection.SendAsync(request, Left(end)).ConfigureAwait(false);
            if (connection.Problem == UpstreamProblem.Timeout || !await connection.ReadHeadAsync(Left(end), MaxHeadBytes, mayUpgrade: false).ConfigureAwait(false))
            {
                return connection.Reason;
            }

            int status = connection.Response.Status;
            if (Settings.Rule is not { } rule)
            {
                return status < 400 ? null : $"it answered with status {status}";
            }

            string? wrong = rule.CheckHead(connection.Response, connection.Head);
            if (wrong is not null || !rule.ReadsBody)
            {
                return wrong;
            }

            connection.BeginBody(toHead: false);
            var body = new MemoryStream();
            while (body.Length < MaxBodyBytes && Environment.TickCount64 < end)
            {
                ReadOnlyMemory<byte> part = await connection.ReadBodyAsync(Left(end)).ConfigureAwait(false);
                if (part.IsEmpty)
                {
                    break;
                }

                body.Write(part.Span[..(int)Math.Min(part.Length, MaxBodyBytes - body.Length)]);
            }

            return connection.Problem != UpstreamProblem.None ? connection.Reason
                : !connection.IsBodyDone && body.Length < MaxBodyBytes ? "it did not send a response in time"
                : rule.CheckBody(body.GetBuffer().AsSpan(0, (int)body.Length));
        }

        /// <summary>Calls <c>grpc.health.v1.Health/Check</c>.</summary>
        private async Task<string?> AskGrpcAsync(UpstreamConnection connection, string host, string service, long end)
        {
            // One message with a prefix of five bytes. Its first field is the name of the service.
            byte[] name = Encoding.UTF8.GetBytes(service);
            byte[] message = name.Length == 0 ? [0, 0, 0, 0, 0] : [0, 0, 0, 0, (byte)(name.Length + 2), 0x0A, (byte)name.Length, .. name];
            byte[] head = Encoding.UTF8.GetBytes($"POST /grpc.health.v1.Health/Check HTTP/1.1\r\nHost: {host}\r\nUser-Agent: NETWebServer (health check)\r\nTE: trailers\r\nContent-Type: application/grpc\r\nContent-Length: {message.Length}\r\n\r\n");
            await connection.SendAsync((byte[])[.. head, .. message], Left(end)).ConfigureAwait(false);
            if (connection.Problem == UpstreamProblem.Timeout || !await connection.ReadHeadAsync(Left(end), MaxHeadBytes, mayUpgrade: false).ConfigureAwait(false))
            {
                return connection.Reason;
            }

            if (connection.Response.Status != 200)
            {
                return $"it answered with status {connection.Response.Status}";
            }

            // An answer without a message has its result in the head.
            string lines = Encoding.Latin1.GetString(connection.Head[..connection.Response.Consumed]);
            connection.BeginBody(toHead: false);
            var body = new MemoryStream();
            while (body.Length < MaxBodyBytes && await connection.ReadBodyAsync(Left(end)).ConfigureAwait(false) is { IsEmpty: false } part)
            {
                body.Write(part.Span);
            }

            if (connection.Problem != UpstreamProblem.None)
            {
                return connection.Reason;
            }

            lines = "\r\n" + lines + "\r\n" + Encoding.Latin1.GetString(connection.Translator!.Trailers);
            const string Result = "\r\ngrpc-status:";
            int start = lines.LastIndexOf(Result, StringComparison.OrdinalIgnoreCase);
            string status = start < 0 ? "" : lines[(start + Result.Length)..].Split('\r')[0].Trim();
            return status switch
            {
                // The first field of the message is 1 for "serving".
                "0" => body.ToArray() is [0, 0, 0, 0, >= 2, 8, 1, ..] ? null : "it says that it is not serving",
                "12" => "it has no health service of gRPC",
                "5" => $"its health service does not know \"{service}\"",
                "" => "it is not a server for gRPC",
                _ => $"its health service failed with the gRPC status {status}",
            };
        }

        private static long Left(long end) => Math.Max(end - Environment.TickCount64, 1);
    }
}
