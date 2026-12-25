using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace NETWebServer.Proxy.Tests;

/// <summary>What a backend received, exactly as it came.</summary>
internal sealed record Received(string Head, string Body, int Connection)
{
    public string Line => Head[..Head.IndexOf("\r\n", StringComparison.Ordinal)];

    /// <summary>The values of all headers with this name.</summary>
    public string[] All(string name) =>
        [.. Head.Split("\r\n").Skip(1).Where(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)).Select(l => l[(name.Length + 1)..].Trim())];

    public string? Header(string name) => All(name) is [var one] ? one : null;
}

/// <summary>One request at a backend, with the raw connection to answer on.</summary>
internal sealed class Call(Received request, Stream stream)
{
    public Received Request => request;

    public Stream Stream => stream;

    /// <summary>Whether the connection waits for another request afterwards.</summary>
    public bool Keep { get; set; } = true;

    public async Task Send(string text) => await stream.WriteAsync(Encoding.Latin1.GetBytes(text));

    public Task Reply(string body, string headers = "", string status = "200 OK") =>
        Send($"HTTP/1.1 {status}\r\nContent-Length: {body.Length}\r\n{headers}\r\n{body}");

    /// <summary>Sends bytes that may be wrong, and closes.</summary>
    public async Task Raw(string text)
    {
        await Send(text);
        Keep = false;
    }
}

/// <summary>A server for the proxy to talk to. It works on raw bytes, so that it can also misbehave.</summary>
internal sealed class Backend : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly Func<Call, Task> _handler;
    private readonly X509Certificate2? _certificate;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Received> _requests = [];
    private readonly List<Task> _tasks = [];
    private int _connections;
    private int _open;
    private bool _stopped;

    public Backend(Func<Call, Task>? handler = null, X509Certificate2? certificate = null)
    {
        _handler = handler ?? (c => c.Reply("ok"));
        _certificate = certificate;
        _listener.Start();
        _tasks.Add(AcceptAsync());
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public string Address => $"127.0.0.1:{Port}";

    public int Connections => Volatile.Read(ref _connections);

    public int Open => Volatile.Read(ref _open);

    /// <summary>Whether bodies are read before the handler runs.</summary>
    public bool ReadsBody { get; init; } = true;

    public IReadOnlyList<Received> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public Received Last => Requests[^1];

    /// <summary>A port where nothing listens.</summary>
    public static int DeadPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        if (_stopped)
        {
            return;
        }

        _stopped = true;
        await _stop.CancelAsync();
        _listener.Dispose();
        await Task.WhenAll(_tasks).WaitAsync(TimeSpan.FromSeconds(10));
        _stop.Dispose();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_stop.Token);
                client.NoDelay = true;
                lock (_requests)
                {
                    _tasks.Add(ServeAsync(client, Interlocked.Increment(ref _connections)));
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or InvalidOperationException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client, int number)
    {
        Interlocked.Increment(ref _open);
        using CancellationTokenRegistration stop = _stop.Token.Register(client.Dispose);
        try
        {
            Stream stream = client.GetStream();
            if (_certificate is not null)
            {
                var tls = new SslStream(stream);
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate });
                stream = tls;
            }

            await using var own = stream;
            var input = new Input(stream);
            while (await input.UntilAsync("\r\n\r\n") is { } head)
            {
                var received = new Received(head, "", number);
                if (ReadsBody)
                {
                    received = received with { Body = await ReadBodyAsync(input, received) };
                }

                lock (_requests)
                {
                    _requests.Add(received);
                }

                var call = new Call(received, stream);
                await _handler(call);
                if (!call.Keep)
                {
                    return;
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException or System.Security.Authentication.AuthenticationException or InvalidOperationException)
        {
        }
        finally
        {
            client.Dispose();
            Interlocked.Decrement(ref _open);
        }
    }

    private static async Task<string> ReadBodyAsync(Input input, Received request)
    {
        if (request.Header("Transfer-Encoding") is "chunked")
        {
            var body = new StringBuilder();
            while (true)
            {
                string line = await input.UntilAsync("\r\n") ?? throw new IOException();
                int size = int.Parse(line.Trim(), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture);
                body.Append(await input.CountAsync(size));
                Assert.Equal("\r\n", await input.CountAsync(2));
                if (size == 0)
                {
                    return body.ToString();
                }
            }
        }

        return request.Header("Content-Length") is { } length ? await input.CountAsync(int.Parse(length, System.Globalization.CultureInfo.InvariantCulture)) : "";
    }

    private sealed class Input(Stream stream)
    {
        private readonly byte[] _buffer = new byte[64 * 1024];
        private readonly StringBuilder _pending = new();

        public async Task<string?> UntilAsync(string end)
        {
            while (true)
            {
                string text = _pending.ToString();
                int found = text.IndexOf(end, StringComparison.Ordinal);
                if (found >= 0)
                {
                    _pending.Remove(0, found + end.Length);
                    return text[..(found + end.Length)];
                }

                if (!await MoreAsync())
                {
                    return _pending.Length == 0 ? null : throw new IOException("ended within a request");
                }
            }
        }

        public async Task<string> CountAsync(int count)
        {
            while (_pending.Length < count)
            {
                if (!await MoreAsync())
                {
                    throw new IOException("ended within a request");
                }
            }

            string result = _pending.ToString(0, count);
            _pending.Remove(0, count);
            return result;
        }

        private async Task<bool> MoreAsync()
        {
            int count = await stream.ReadAsync(_buffer);
            _pending.Append(Encoding.Latin1.GetString(_buffer, 0, count));
            return count > 0;
        }
    }
}
