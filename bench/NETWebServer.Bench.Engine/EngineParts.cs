using NETWebServer.Bench.Common;
using NETWebServer.Configuration;
using NETWebServer.Core;
using NETWebServer.Http;
using NETWebServer.Http.Server;
using NETWebServer.Logging;
using NETWebServer.Net;

namespace NETWebServer.Bench.Engine;

/// <summary>The parts of the real server that a subject needs, built from a configuration like a real one.</summary>
public sealed class EngineParts : IListenerEvents, IDisposable
{
    private readonly LogPump _logs = new();
    private readonly TimerWheel _timers = new();

    public EngineParts(SubjectSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Http = Configure(settings);
        Log = new ErrorLog(_logs.Open(new ConsoleErrorOutput(), LogOverflow.Drop, immediate: true), LogLevel.Error);
        Pipeline = settings.Form == SubjectForm.Bare ? new BarePipeline(Log) : new RequestPipeline(Log);

        // No budget: the other subjects have none either, and the runner compares what is really used.
        var budget = new MemoryBudget(1L << 40);
        Connections = new ConnectionTable(budget, settings.ConnectionsMax, maxPerClient: 0);
        Endpoint = new Http1Endpoint(Http, Pipeline, new HttpServices(new BufferPool(budget), budget, Log, _timers), _timers, "0");
    }

    public HttpListenerSettings Http { get; }

    public ErrorLog Log { get; }

    public RequestPipeline Pipeline { get; }

    public ConnectionTable Connections { get; }

    public Http1Endpoint Endpoint { get; }

    public void Dispose()
    {
        _timers.Dispose();
        _logs.Dispose();
    }

    void IListenerEvents.Refused(ClientAddress client, Refusal reason) =>
        Log.Write(LogLevel.Error, LogEvent.ConnectionRefusedLimit, $"refused a connection: {reason}");

    void IListenerEvents.AcceptFailed(Exception error) =>
        Log.Write(LogLevel.Error, LogEvent.AcceptFailed, "cannot accept a connection", error);

    private static HttpListenerSettings Configure(SubjectSettings settings)
    {
        // server_tokens none and unlimited requests per connection, because Kestrel is set up that way.
        string text = $$"""
            http {
                access_log off;
                server_tokens none;
                keepalive_requests {{int.MaxValue}};
                large_client_header_buffers 1 {{settings.RequestHeaderMax}};
                max_headers {{settings.HeaderCountMax}};
                client_header_timeout {{settings.HeaderTimeout.TotalMilliseconds:F0}}ms;
                keepalive_timeout {{settings.KeepAliveTimeout.TotalMilliseconds:F0}}ms;
                client_max_body_size {{settings.BodyMax}};
                server {
                    listen {{settings.Listen}} backlog={{settings.Backlog}};
                    location / { }
                }
            }
            """;
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, text);
            IHttpFeature[] features = [new BenchHandler()];
            ConfigResult result = new ConfigBinder(HttpCoreSettings.Directives).Bind(ConfigDocument.Load(path));
            var problems = new List<ConfigProblem>(result.Errors);
            HttpConfig? http = result.Ok ? HttpConfig.Build(result, features, _ => null, problems) : null;
            return problems.Count == 0 ? http!.Listeners[0] : throw new ConfigException(problems[0]);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>The engine without locations, path rules and phases.</summary>
    private sealed class BarePipeline(ErrorLog log) : RequestPipeline(log)
    {
        public override ValueTask<bool> RunAsync(HttpExchange exchange)
        {
            exchange.Location = exchange.Server.Root;
            ValueTask<PhaseResult> answer = BenchHandler.Answer(exchange, exchange.PathAndQuery);
            if (!answer.IsCompletedSuccessfully)
            {
                return FinishAsync(answer);
            }

            _ = answer.Result;
            return new ValueTask<bool>(true);
        }

        private static async ValueTask<bool> FinishAsync(ValueTask<PhaseResult> answer)
        {
            try
            {
                await answer.ConfigureAwait(false);
                return true;
            }
            catch (HttpFailure)
            {
                return false;
            }
        }
    }

    /// <summary>Standard output belongs to the conversation with the runner.</summary>
    private sealed class ConsoleErrorOutput : LogOutput
    {
        private readonly Stream _stream = Console.OpenStandardError();

        public override string Name => "stderr";

        public override void Write(ReadOnlySpan<byte> bytes) => _stream.Write(bytes);
    }
}
