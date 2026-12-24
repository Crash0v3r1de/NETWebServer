using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using NETWebServer.Bench.Common;
using NETWebServer.Bench.Runner;
using NETWebServer.Bench.Runner.Remote;
using NETWebServer.Bench.Runner.Subjects;

namespace NETWebServer.Bench.Tests;

public sealed class ControlChannelTests : IDisposable
{
    private static readonly byte[] Code = OneTimeCode.ToKey("ABCDE-FGH23-45678-9JKMN")!;
    private static readonly byte[] OtherCode = OneTimeCode.ToKey("ABCDE-FGH23-45678-9JKMP")!;

    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(20));

    public void Dispose() => _limit.Dispose();

    [Fact]
    public void Codes_are_random_and_forgive_typing()
    {
        string code = OneTimeCode.Create();
        Assert.Matches("^([0-9A-Z]{5}-){3}[0-9A-Z]{5}$", code);
        Assert.NotEqual(code, OneTimeCode.Create());
        Assert.Equal(OneTimeCode.ToKey(code), OneTimeCode.ToKey(code.ToLowerInvariant().Replace("-", "", StringComparison.Ordinal)));
        Assert.Equal(OneTimeCode.ToKey("00000-11111-22222-33333"), OneTimeCode.ToKey("ooooo-iilll-22222-33333"));
        Assert.Null(OneTimeCode.ToKey(""));
        Assert.Null(OneTimeCode.ToKey("ABCDE-FGH23-45678-9JKM"));
        Assert.Null(OneTimeCode.ToKey("ABCDE-FGH23-45678-9JKM!"));
    }

    [Fact]
    public async Task The_right_code_carries_messages_both_ways()
    {
        (ControlChannel server, ControlChannel load, _, _) = await OpenAsync();
        for (int i = 0; i < 3; i++)
        {
            await load.SendAsync(new ControlRequest(ControlCommand.Start) { Subject = $"s{i}" }, ControlJson.Default.ControlRequest, _limit.Token);
            Assert.Equal($"s{i}", (await server.ReceiveAsync(ControlJson.Default.ControlRequest, _limit.Token))!.Subject);
            await server.SendAsync(new ControlReply(ControlStatus.Ok) { Port = i }, ControlJson.Default.ControlReply, _limit.Token);
            Assert.Equal(i, (await load.ReceiveAsync(ControlJson.Default.ControlReply, _limit.Token))!.Port);
        }
    }

    [Fact]
    public async Task A_wrong_code_is_refused_by_the_server()
    {
        (Socket a, Socket b) = await PairAsync();
        Task connect = ControlChannel.ConnectAsync(new NetworkStream(b, true), OtherCode, _limit.Token);
        await Assert.ThrowsAsync<ControlException>(async () => await ControlChannel.AcceptAsync(new NetworkStream(a, true), Code, _limit.Token));
        a.Dispose();
        await Assert.ThrowsAsync<ControlException>(async () => await connect);
    }

    /// <summary>A program that pretends to be the server must not get commands.</summary>
    [Fact]
    public async Task A_false_server_is_refused_by_the_load_machine()
    {
        (Socket a, Socket b) = await PairAsync();
        Task connect = ControlChannel.ConnectAsync(new NetworkStream(b, true), Code, _limit.Token);
        byte[] answer = new byte[64];
        await a.SendAsync(new byte[32], SocketFlags.None);
        await new NetworkStream(a).ReadExactlyAsync(answer, _limit.Token);

        // Sending the client's own proof back must not work either.
        await a.SendAsync(answer.AsMemory(32), SocketFlags.None);
        await Assert.ThrowsAsync<ControlException>(async () => await connect);
    }

    [Fact]
    public async Task A_changed_message_is_refused()
    {
        (ControlChannel server, ControlChannel load, MemoryLink link, Socket raw) = await OpenAsync();
        link.Hold = true;
        await load.SendAsync(new ControlRequest(ControlCommand.Stop), ControlJson.Default.ControlRequest, _limit.Token);
        byte[] frame = link.Last;
        frame[10] ^= 1;
        await raw.SendAsync(frame, SocketFlags.None);
        await Assert.ThrowsAsync<ControlException>(async () => await server.ReceiveAsync(ControlJson.Default.ControlRequest, _limit.Token));
    }

    [Fact]
    public async Task A_repeated_message_is_refused()
    {
        (ControlChannel server, ControlChannel load, MemoryLink link, Socket raw) = await OpenAsync();
        await load.SendAsync(new ControlRequest(ControlCommand.Stop), ControlJson.Default.ControlRequest, _limit.Token);
        await raw.SendAsync(link.Last, SocketFlags.None);
        Assert.NotNull(await server.ReceiveAsync(ControlJson.Default.ControlRequest, _limit.Token));
        await Assert.ThrowsAsync<ControlException>(async () => await server.ReceiveAsync(ControlJson.Default.ControlRequest, _limit.Token));
    }

    [Fact]
    public async Task A_huge_message_is_refused_before_it_is_read()
    {
        (ControlChannel server, _, _, Socket raw) = await OpenAsync();
        byte[] header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, ControlChannel.MaxMessage + 1);
        await raw.SendAsync(header, SocketFlags.None);
        await Assert.ThrowsAsync<ControlException>(async () => await server.ReceiveAsync(ControlJson.Default.ControlRequest, _limit.Token));
    }

    [Fact]
    public async Task Server_role_answers_only_known_names_and_one_machine()
    {
        var host = new FakeHost();
        BenchDefinition definition = BenchDefinition.Load(Path.Combine(AppContext.BaseDirectory, "bench", "quick.conf"));
        var listen = new IPEndPoint(IPAddress.Loopback, FreePort());
        var role = new ServerRole(_ => (definition, host), listen, IPAddress.Loopback, Code, t => t);
        Task<bool> run = role.RunAsync(_limit.Token);

        // Before "hello" with the same package nothing is answered.
        using (ControlChannel early = await ConnectAsync(listen))
        {
            Assert.Equal(ControlStatus.Refused, (await AskAsync(early, new ControlRequest(ControlCommand.Stop))).Status);
            Assert.Equal(ControlStatus.Refused, (await AskAsync(early, new ControlRequest(ControlCommand.Hello) { Version = "other" })).Status);
        }

        await using (var remote = new RemoteSubjectHost(listen, Code, definition.Hash, quick: true))
        {
            await remote.ConnectAsync(_limit.Token);
            Assert.Equal(["kestrel"], remote.Available);
            await Assert.ThrowsAsync<SubjectUnavailableException>(() => remote.StartAsync(new Candidate("cmd.exe", "bare", 0), "browser_like", _limit.Token));
            await Assert.ThrowsAsync<ControlException>(() => remote.StartAsync(new Candidate("kestrel", "-x", 0), "browser_like", _limit.Token));
            await Assert.ThrowsAsync<ControlException>(() => remote.StartAsync(new Candidate("kestrel", "bare", 65), "browser_like", _limit.Token));
            Assert.Equal(42, (await remote.CountersAsync(_limit.Token)).Threads);

            // A second machine is turned away while the first is connected.
            await Assert.ThrowsAnyAsync<Exception>(() => ConnectAsync(listen));
        }

        await using var wrong = new RemoteSubjectHost(listen, OtherCode, definition.Hash, quick: true);
        await Assert.ThrowsAsync<ControlException>(() => wrong.ConnectAsync(_limit.Token));
        Assert.False(run.IsCompleted);
        Assert.True(host.Stopped > 0);
    }

    /// <summary>The probe must notice a changed request and accept an unchanged one.</summary>
    [Theory]
    [InlineData("GET /hello HTTP/1.1\r\nHost: a\r\nHost: b\r\n\r\n", "HTTP/1.1 200 ")]
    [InlineData("GET /hello HTTP/1.1\r\nHost: a\r\n\r\n", "HTTP/1.1 400 ")]
    public async Task Filter_probe_compares_every_byte(string arrives, string reply)
    {
        (Socket a, Socket b) = await PairAsync();
        using (a)
        using (b)
        {
            // The bytes are handed over directly, because this test may itself run behind a filter.
            await FilterProbe.AnswerAsync(a, System.Text.Encoding.ASCII.GetBytes(arrives), _limit.Token);
            byte[] start = new byte[reply.Length];
            await new NetworkStream(b).ReadExactlyAsync(start, _limit.Token);
            Assert.Equal(reply, System.Text.Encoding.ASCII.GetString(start));
        }
    }

    private async Task<(ControlChannel Server, ControlChannel Load, MemoryLink Link, Socket Raw)> OpenAsync()
    {
        (Socket a, Socket b) = await PairAsync();
        var link = new MemoryLink(b);
        Task<ControlChannel> accept = ControlChannel.AcceptAsync(new NetworkStream(a, true), Code, _limit.Token);
        ControlChannel load = await ControlChannel.ConnectAsync(link, Code, _limit.Token);
        return (await accept, load, link, b);
    }

    private async Task<ControlReply> AskAsync(ControlChannel channel, ControlRequest request)
    {
        await channel.SendAsync(request, ControlJson.Default.ControlRequest, _limit.Token);
        return (await channel.ReceiveAsync(ControlJson.Default.ControlReply, _limit.Token))!;
    }

    private async Task<ControlChannel> ConnectAsync(IPEndPoint server)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(server, _limit.Token);
        return await ControlChannel.ConnectAsync(new NetworkStream(socket, true), Code, _limit.Token);
    }

    private static async Task<(Socket Server, Socket Client)> PairAsync()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await client.ConnectAsync(listener.LocalEndPoint!);
        return (await listener.AcceptAsync(), client);
    }

    private static int FreePort()
    {
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.LocalEndPoint!).Port;
    }

    /// <summary>Keeps the last message that was sent, and can hold it back.</summary>
    private sealed class MemoryLink(Socket socket) : NetworkStream(socket, ownsSocket: true)
    {
        public byte[] Last { get; private set; } = [];

        public bool Hold { get; set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Last = buffer.ToArray();
            return Hold ? ValueTask.CompletedTask : base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class FakeHost : ISubjectHost
    {
        public int Stopped { get; private set; }

        public bool IsLocal => true;

        public string Os => "windows";

        public string Environment => "test";

        public IReadOnlyList<string> Available => ["kestrel"];

        public Task<bool> IsHttpFilteredAsync(CancellationToken stop) => Task.FromResult(false);

        public Task<StartedSubject> StartAsync(Candidate candidate, string scenario, CancellationToken stop) => candidate.Subject == "kestrel"
            ? Task.FromResult(new StartedSubject(new IPEndPoint(IPAddress.Loopback, 1), 1, 1, ""))
            : throw new SubjectUnavailableException("unknown");

        public Task<Counters> CountersAsync(CancellationToken stop) => Task.FromResult(new Counters { Threads = 42 });

        public Task CollectAsync(CancellationToken stop) => Task.CompletedTask;

        public Task StopAsync()
        {
            Stopped++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
