using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace NETWebServer.Proxy.Tests;

internal enum AppKind
{
    FastCgi,
    Uwsgi,
    Scgi,
    Memcached,
}

/// <summary>One request at an application, with the raw connection to answer on.</summary>
internal sealed class AppCall(IReadOnlyList<(string Name, string Value)> parameters, string body, Stream stream)
{
    public IReadOnlyList<(string Name, string Value)> Parameters => parameters;

    public string Body => body;

    /// <summary>For memcached: the command.</summary>
    public string Command { get; init; } = "";

    public Stream Stream => stream;

    /// <summary>The only value of a parameter, or null.</summary>
    public string? this[string name] => parameters.Where(p => p.Name == name).ToArray() is [var one] ? one.Value : null;

    public async Task Send(string text) => await stream.WriteAsync(Encoding.Latin1.GetBytes(text));

    public static string Record(int type, string data, int padding = 0) =>
        $"\u0001{(char)type}\0\u0001{(char)(data.Length >> 8)}{(char)(data.Length & 255)}{(char)padding}\0{data}{new string('\0', padding)}";

    /// <summary>A whole FastCGI answer.</summary>
    public static string Records(string output) => Record(6, output, 3) + Record(6, "") + Record(3, new string('\0', 8));
}

/// <summary>An application server that reads requests strictly, one for each connection except with memcached.</summary>
internal sealed class AppBackend : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly AppKind _kind;
    private readonly Func<AppCall, Task> _handler;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _tasks = [];
    private readonly List<AppCall> _calls = [];

    public AppBackend(AppKind kind, Func<AppCall, Task> handler)
    {
        _kind = kind;
        _handler = handler;
        _listener.Start();
        _tasks.Add(AcceptAsync());
    }

    public string Address => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

    public int Connections { get; private set; }

    /// <summary>Why a request could not be read.</summary>
    public string? Error { get; private set; }

    public IReadOnlyList<AppCall> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    public AppCall Last => Calls[^1];

    public async ValueTask DisposeAsync()
    {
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
                Connections++;
                _tasks.Add(ServeAsync(client));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or InvalidOperationException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        // A TcpClient that was closed has no socket any more.
        Socket socket = client.Client;
        using CancellationTokenRegistration stop = _stop.Token.Register(client.Dispose);
        try
        {
            await using NetworkStream stream = client.GetStream();
            do
            {
                AppCall call = _kind switch
                {
                    AppKind.FastCgi => await ReadFastCgiAsync(stream),
                    AppKind.Uwsgi => await ReadUwsgiAsync(stream),
                    AppKind.Scgi => await ReadScgiAsync(stream),
                    _ => await ReadCommandAsync(stream),
                };
                lock (_calls)
                {
                    _calls.Add(call);
                }

                await _handler(call);
            }
            while (_kind == AppKind.Memcached);

            // As real servers do: no reset if the other side has sent more than was read.
            socket.Shutdown(SocketShutdown.Send);
            byte[] rest = new byte[4096];
            while (await stream.ReadAsync(rest) > 0)
            {
            }
        }
        catch (InvalidDataException e)
        {
            Error = e.Message;
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or InvalidOperationException)
        {
        }
        finally
        {
            client.Dispose();
        }
    }

    private static void Require(bool condition, string problem)
    {
        if (!condition)
        {
            throw new InvalidDataException(problem);
        }
    }

    private static async Task<byte[]> ReadAsync(Stream stream, int count)
    {
        byte[] data = new byte[count];
        await stream.ReadExactlyAsync(data);
        return data;
    }

    private static async Task<AppCall> ReadFastCgiAsync(Stream stream)
    {
        var parameters = new MemoryStream();
        var body = new StringBuilder();
        int stage = 0;
        while (true)
        {
            byte[] header = await ReadAsync(stream, 8);
            Require(header[0] == 1 && header[2] == 0 && header[3] == 1, "a record has the wrong version or number");
            byte[] data = await ReadAsync(stream, BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4)));
            await ReadAsync(stream, header[6]);
            switch (header[1])
            {
                case 1:
                    Require(stage == 0 && data is [0, 1, 0, 0, 0, 0, 0, 0], "the start is wrong");
                    stage = 1;
                    break;
                case 4:
                    Require(stage == 1, "parameters are in the wrong place");
                    parameters.Write(data);
                    stage = data.Length == 0 ? 2 : 1;
                    break;
                case 5:
                    Require(stage == 2, "input is in the wrong place");
                    if (data.Length == 0)
                    {
                        return new AppCall(ReadPairs(parameters.ToArray()), body.ToString(), stream);
                    }

                    body.Append(Encoding.Latin1.GetString(data));
                    break;
                default:
                    throw new InvalidDataException("an unknown record");
            }
        }
    }

    private static List<(string Name, string Value)> ReadPairs(ReadOnlySpan<byte> data)
    {
        List<(string Name, string Value)> pairs = [];
        while (!data.IsEmpty)
        {
            int name = ReadLength(ref data);
            int value = ReadLength(ref data);
            pairs.Add((Encoding.Latin1.GetString(data[..name]), Encoding.Latin1.GetString(data.Slice(name, value))));
            data = data[(name + value)..];
        }

        return pairs;

        static int ReadLength(ref ReadOnlySpan<byte> data)
        {
            int size = data[0] < 128 ? 1 : 4;
            int length = size == 1 ? data[0] : (int)(BinaryPrimitives.ReadUInt32BigEndian(data) & 0x7FFFFFFF);
            data = data[size..];
            return length;
        }
    }

    private static async Task<AppCall> ReadUwsgiAsync(Stream stream)
    {
        byte[] header = await ReadAsync(stream, 4);
        byte[] data = await ReadAsync(stream, BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(1)));
        List<(string Name, string Value)> pairs = [("modifiers", $"{header[0]} {header[3]}")];
        for (int at = 0; at < data.Length;)
        {
            pairs.Add((Next(), Next()));

            string Next()
            {
                int length = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at));
                at += 2 + length;
                return Encoding.Latin1.GetString(data, at - length, length);
            }
        }

        return new AppCall(pairs, await ReadBodyAsync(stream, pairs), stream);
    }

    private static async Task<AppCall> ReadScgiAsync(Stream stream)
    {
        string length = "";
        while (await ReadAsync(stream, 1) is [var digit] && digit != ':')
        {
            length += (char)digit;
        }

        string[] parts = Encoding.Latin1.GetString(await ReadAsync(stream, int.Parse(length, System.Globalization.CultureInfo.InvariantCulture))).Split('\0');
        Require((await ReadAsync(stream, 1))[0] == ',' && parts.Length % 2 == 1 && parts[^1].Length == 0, "the block has the wrong length");
        List<(string Name, string Value)> pairs = [];
        for (int i = 0; i + 1 < parts.Length; i += 2)
        {
            pairs.Add((parts[i], parts[i + 1]));
        }

        Require(pairs[0].Name == "CONTENT_LENGTH" && pairs.Contains(("SCGI", "1")), "required parameters are missing");
        return new AppCall(pairs, await ReadBodyAsync(stream, pairs), stream);
    }

    private static async Task<string> ReadBodyAsync(Stream stream, List<(string Name, string Value)> pairs) =>
        Encoding.Latin1.GetString(await ReadAsync(stream, int.Parse(pairs.Single(p => p.Name == "CONTENT_LENGTH").Value, System.Globalization.CultureInfo.InvariantCulture)));

    private static async Task<AppCall> ReadCommandAsync(Stream stream)
    {
        string line = "";
        while (!line.EndsWith("\r\n", StringComparison.Ordinal))
        {
            line += (char)(await ReadAsync(stream, 1))[0];
        }

        return new AppCall([], "", stream) { Command = line[..^2] };
    }
}
