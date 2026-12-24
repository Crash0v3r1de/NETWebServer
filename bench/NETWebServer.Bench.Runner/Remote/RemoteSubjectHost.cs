using System.Net;
using System.Net.Sockets;
using NETWebServer.Bench.Common;
using NETWebServer.Bench.Runner.Subjects;

namespace NETWebServer.Bench.Runner.Remote;

/// <summary>Machine B's side of the control channel. Connects again by itself after a network fault.</summary>
internal sealed class RemoteSubjectHost(IPEndPoint server, byte[] code, string definitionHash, bool quick) : ISubjectHost
{
    // Starting a subject and a full collection with 50,000 connections are the slowest answers.
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReconnectFor = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _turn = new(1, 1);
    private ControlChannel? _channel;

    public bool IsLocal => IPAddress.IsLoopback(server.Address) || MachineInfo.InterfaceOf(server.Address) is not null;

    public string Os { get; private set; } = "";

    public string Environment { get; private set; } = "";

    public IReadOnlyList<string> Available { get; private set; } = [];

    /// <exception cref="ControlException">Wrong code, or a different package.</exception>
    public async Task ConnectAsync(CancellationToken stop)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                await TryConnectAsync(stop);
                return;
            }
            catch (EndOfStreamException) when (attempt < 4)
            {
                // The server role turns others away while it is still ending our previous session.
                await Task.Delay(500, stop);
            }
        }
    }

    private async Task TryConnectAsync(CancellationToken stop)
    {
        var socket = new Socket(server.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            await socket.ConnectAsync(server, limit.Token);
            _channel = await ControlChannel.ConnectAsync(new NetworkStream(socket, ownsSocket: true), code, stop);
        }
        catch (Exception e)
        {
            socket.Dispose();
            throw e is OperationCanceledException && !stop.IsCancellationRequested ? new IOException("the server role does not answer") : e;
        }

        ControlReply hello = await AskAsync(
            new ControlRequest(ControlCommand.Hello) { Version = MachineInfo.Version, DefinitionHash = definitionHash, Quick = quick }, stop);
        Os = hello.Os;
        Environment = hello.Text;
        Available = hello.Available;
    }

    public async Task<StartedSubject> StartAsync(Candidate candidate, string scenario, CancellationToken stop)
    {
        await ReconnectAsync(stop);
        ControlReply reply = await AskAsync(new ControlRequest(ControlCommand.Start)
        {
            Subject = candidate.Subject, Form = candidate.Form, Processors = candidate.Processors, Scenario = scenario,
        }, stop);
        return new StartedSubject(new IPEndPoint(server.Address, reply.Port), reply.StartupMs, reply.ProgramBytes, reply.Text);
    }

    public async Task<Counters> CountersAsync(CancellationToken stop) =>
        (await AskAsync(new ControlRequest(ControlCommand.Counters), stop)).Counters ?? throw new SubjectFailedException("no counters were sent");

    public async Task<bool> IsHttpFilteredAsync(CancellationToken stop) =>
        (await AskAsync(new ControlRequest(ControlCommand.Filter), stop)).HttpFiltered;

    public Task CollectAsync(CancellationToken stop) => AskAsync(new ControlRequest(ControlCommand.Collect), stop);

    public async Task StopAsync()
    {
        if (_channel is not null)
        {
            try
            {
                await AskAsync(new ControlRequest(ControlCommand.Stop), CancellationToken.None);
            }
            catch (IOException)
            {
                // Without a connection the server role stops the subject by itself.
            }
        }
    }

    public async Task<LinkSpeed> MeasureSpeedAsync(CancellationToken stop)
    {
        ControlReply reply = await AskAsync(new ControlRequest(ControlCommand.Speed), stop);
        return await SpeedTest.MeasureAsync(new IPEndPoint(server.Address, reply.Port), stop);
    }

    public ValueTask DisposeAsync()
    {
        _channel?.Dispose();
        _turn.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task ReconnectAsync(CancellationToken stop)
    {
        DateTime giveUp = DateTime.UtcNow + ReconnectFor;
        while (_channel is null)
        {
            try
            {
                await ConnectAsync(stop);
            }
            catch (Exception e) when (e is IOException or SocketException && DateTime.UtcNow < giveUp)
            {
                Console.WriteLine("No connection to the server role. Trying again.");
                await Task.Delay(TimeSpan.FromSeconds(10), stop);
            }
        }
    }

    private async Task<ControlReply> AskAsync(ControlRequest request, CancellationToken stop)
    {
        await _turn.WaitAsync(stop);
        try
        {
            ControlChannel channel = _channel ?? throw new IOException("not connected to the server role");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            limit.CancelAfter(AnswerLimit);
            await channel.SendAsync(request, ControlJson.Default.ControlRequest, limit.Token);
            ControlReply reply = await channel.ReceiveAsync(ControlJson.Default.ControlReply, limit.Token)
                ?? throw new IOException("the server role closed the connection");
            return reply.Status switch
            {
                ControlStatus.Ok => reply,
                ControlStatus.Unavailable => throw new SubjectUnavailableException(reply.Text),
                ControlStatus.SubjectFailed => throw new SubjectFailedException(reply.Text),
                _ => throw new ControlException(reply.Text),
            };
        }
        catch (Exception e) when (e is IOException or OperationCanceledException)
        {
            // Half a message may have been sent or read, so this connection cannot be used again.
            _channel?.Dispose();
            _channel = null;
            throw e is OperationCanceledException && !stop.IsCancellationRequested ? new IOException("the server role did not answer in time") : e;
        }
        finally
        {
            _turn.Release();
        }
    }
}
