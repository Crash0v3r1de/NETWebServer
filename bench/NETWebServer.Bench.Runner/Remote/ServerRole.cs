using System.Net;
using System.Net.Sockets;
using NETWebServer.Bench.Runner.Subjects;

namespace NETWebServer.Bench.Runner.Remote;

/// <summary>Machine A: starts and stops subjects when the load machine asks for it.</summary>
/// <param name="hosts">Subject hosts for the full and the quick definition.</param>
/// <param name="listen">The address and port the owner chose.</param>
/// <param name="client">The only address allowed to connect, or null for any that knows the code.</param>
/// <param name="code">The key made from the one-time code.</param>
/// <param name="clean">Removes names and addresses from texts.</param>
internal sealed class ServerRole(
    Func<bool, (BenchDefinition Definition, ISubjectHost Host)> hosts, IPEndPoint listen, IPAddress? client, byte[] code, Func<string, string> clean)
{
    /// <summary>More wrong codes than this means that someone is trying, so the program ends.</summary>
    private const int MaxWrongCodes = 10;

    // A run asks for counters every second. A search between runs takes at most minutes.
    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(30);

    /// <returns>False when it ended because of too many wrong codes.</returns>
    public async Task<bool> RunAsync(CancellationToken stop)
    {
        using var listener = new Socket(listen.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(listen);
        listener.Listen(4);
        int wrong = 0;
        while (wrong < MaxWrongCodes)
        {
            using Socket socket = await listener.AcceptAsync(stop);
            socket.NoDelay = true;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            IPAddress from = ((IPEndPoint)socket.RemoteEndPoint!).Address;
            if (client is not null && !client.Equals(from))
            {
                Console.WriteLine("Refused a connection from an address that is not the load machine.");
                continue;
            }

            try
            {
                using ControlChannel channel = await ControlChannel.AcceptAsync(new NetworkStream(socket), code, stop);
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} The load machine is connected.");
                await ServeAsync(channel, from, listener, stop);
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} The load machine has left. Waiting for it to come back; press Ctrl+C to end.");
            }
            catch (ControlException e)
            {
                wrong++;
                Console.WriteLine($"Refused: {e.Message} ({wrong} of {MaxWrongCodes}).");
                await Task.Delay(1000, stop);
            }
            catch (Exception e) when (e is IOException or SocketException || (e is OperationCanceledException && !stop.IsCancellationRequested))
            {
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} The connection ended.");
            }
        }

        Console.WriteLine("Too many wrong codes. Start again to get a new code.");
        return false;
    }

    private async Task ServeAsync(ControlChannel channel, IPAddress from, Socket listener, CancellationToken stop)
    {
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(stop);
        Task others = RefuseOthersAsync(listener, ended.Token);
        ISubjectHost? host = null;
        try
        {
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop);
                idle.CancelAfter(IdleLimit);
                if (await channel.ReceiveAsync(ControlJson.Default.ControlRequest, idle.Token) is not { } request)
                {
                    return;
                }

                ControlReply reply;
                if (request.Command == ControlCommand.Hello && host is null)
                {
                    (BenchDefinition definition, ISubjectHost chosen) = hosts(request.Quick);
                    reply = Greet(request, definition, chosen);
                    host = reply.Status == ControlStatus.Ok ? chosen : null;
                }
                else
                {
                    reply = host is null ? new(ControlStatus.Refused) { Text = "say hello first" } : await AnswerAsync(host, request, from, stop);
                }

                await channel.SendAsync(reply, ControlJson.Default.ControlReply, stop);
            }
        }
        finally
        {
            await ended.CancelAsync();
            await others;
            if (host is not null)
            {
                await host.StopAsync();
            }
        }
    }

    private static ControlReply Greet(ControlRequest request, BenchDefinition definition, ISubjectHost host) =>
        request.Version != MachineInfo.Version || request.DefinitionHash != definition.Hash
            ? new(ControlStatus.Refused) { Text = $"the two machines have different test packages; this one is {MachineInfo.Version}" }
            : new(ControlStatus.Ok) { Text = host.Environment, Os = host.Os, Available = host.Available };

    private async Task<ControlReply> AnswerAsync(ISubjectHost host, ControlRequest request, IPAddress from, CancellationToken stop)
    {
        try
        {
            switch (request.Command)
            {
                case ControlCommand.Start:
                    if (request.Form is not ("bare" or "integrated" or "reference") || request.Processors is < 0 or > 64)
                    {
                        return new(ControlStatus.Refused) { Text = "unknown form or processor count" };
                    }

                    // The host starts only subjects and scenarios from its own lists.
                    var candidate = new Candidate(request.Subject, request.Form, request.Processors);
                    StartedSubject started = await host.StartAsync(candidate, request.Scenario, stop);
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss} {request.Scenario}: {candidate}");
                    return new(ControlStatus.Ok)
                    {
                        Port = started.Server.Port, StartupMs = started.StartupMs, ProgramBytes = started.ProgramBytes, Text = clean(started.Config),
                    };
                case ControlCommand.Counters:
                    return new(ControlStatus.Ok) { Counters = await host.CountersAsync(stop) };
                case ControlCommand.Collect:
                    await host.CollectAsync(stop);
                    return new(ControlStatus.Ok);
                case ControlCommand.Stop:
                    await host.StopAsync();
                    return new(ControlStatus.Ok);
                case ControlCommand.Filter:
                    return new(ControlStatus.Ok) { HttpFiltered = await host.IsHttpFilteredAsync(stop) };
                case ControlCommand.Speed:
                    await host.StopAsync();
                    int port = SpeedTest.Serve(listen.Address, from, stop);
                    return new(ControlStatus.Ok) { Port = port };
                default:
                    return new(ControlStatus.Refused) { Text = "unknown command" };
            }
        }
        catch (SubjectUnavailableException e)
        {
            return new(ControlStatus.Unavailable) { Text = clean(e.Message) };
        }
        catch (SubjectFailedException e)
        {
            return new(ControlStatus.SubjectFailed) { Text = clean(e.Message) };
        }
    }

    /// <summary>Only one load machine at a time. Others are turned away without a word.</summary>
    private static async Task RefuseOthersAsync(Socket listener, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                (await listener.AcceptAsync(stop)).Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            // The session is over; the main loop accepts again.
        }
    }
}
