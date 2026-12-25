using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

// The load client for HTTP/3 and HTTP/2 of encrypted.py. Prints one line of JSON.
if (args.Length != 7 || args[0] is not ("load" or "idle" or "new"))
{
    Console.Error.WriteLine("""
        nws-quicload load|idle|new URL 2.0|3.0 CONNECTIONS STREAMS SECONDS AUTHORITY

          load  sends requests on every stream of every connection for SECONDS
          idle  opens the connections, makes one request on each and waits for SECONDS; prints a line when all are open
          new   opens QUIC connections and closes them, CONNECTIONS at the same time, for SECONDS
        """);
    return 2;
}

string mode = args[0];
var url = new Uri(args[1]);
var version = Version.Parse(args[2]);
int connections = int.Parse(args[3], CultureInfo.InvariantCulture);
int streams = int.Parse(args[4], CultureInfo.InvariantCulture);
int seconds = int.Parse(args[5], CultureInfo.InvariantCulture);

var trust = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
trust.CustomTrustStore.ImportFromPemFile(args[6]);

var times = new ConcurrentBag<List<double>>();
long bytes = 0;
int errors = 0;
string? firstError = null;
var clock = Stopwatch.StartNew();

void Failed(Exception e)
{
    Interlocked.Increment(ref errors);
    Interlocked.CompareExchange(ref firstError, e.GetBaseException().Message, null);
}

if (mode == "new")
{
    IPAddress address = (await Dns.GetHostAddressesAsync(url.Host))[0];
    var options = new QuicClientConnectionOptions
    {
        RemoteEndPoint = new IPEndPoint(address, url.Port),
        DefaultCloseErrorCode = 0x100,
        DefaultStreamErrorCode = 0x100,
        MaxInboundUnidirectionalStreams = 3,
        ClientAuthenticationOptions = new SslClientAuthenticationOptions
        {
            TargetHost = url.Host,
            ApplicationProtocols = [SslApplicationProtocol.Http3],
            CertificateChainPolicy = trust,
        },
    };
    await Task.WhenAll(Enumerable.Range(0, connections).Select(_ => Task.Run(async () =>
    {
        var mine = new List<double>();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                await using QuicConnection connection = await QuicConnection.ConnectAsync(options);
                mine.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                await connection.CloseAsync(0x100);
            }
            catch (QuicException e)
            {
                Failed(e);
            }
        }

        times.Add(mine);
    })));
}
else
{
    var clients = new List<HttpClient>();
    for (int i = 0; i < connections; i++)
    {
        var handler = new SocketsHttpHandler { UseProxy = false, PooledConnectionIdleTimeout = TimeSpan.FromMinutes(30), EnableMultipleHttp2Connections = false };
        handler.SslOptions.CertificateChainPolicy = trust;
        clients.Add(new HttpClient(handler) { DefaultRequestVersion = version, DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact });
    }

    async Task<bool> Request(HttpClient client)
    {
        try
        {
            using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            await using Stream body = await response.Content.ReadAsStreamAsync();
            byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
            int size;
            while ((size = await body.ReadAsync(buffer)) > 0)
            {
                Interlocked.Add(ref bytes, size);
            }

            ArrayPool<byte>.Shared.Return(buffer);
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            Failed(e);
            return false;
        }
    }

    await Parallel.ForEachAsync(clients, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (client, _) => await Request(client));
    if (mode == "idle")
    {
        Console.WriteLine($"{{\"open\":{connections - errors}}}");
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        return 0;
    }

    bytes = 0;
    clock.Restart();
    await Task.WhenAll(clients.SelectMany(client => Enumerable.Range(0, streams).Select(_ => Task.Run(async () =>
    {
        var mine = new List<double>();
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            long start = Stopwatch.GetTimestamp();
            if (await Request(client))
            {
                mine.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
        }

        times.Add(mine);
    }))));
}

double elapsed = clock.Elapsed.TotalSeconds;
double[] all = [.. times.SelectMany(t => t).Order()];
double At(double part) => all.Length == 0 ? 0 : all[(int)(all.Length * part)];
Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"{{\"count\":{all.Length},\"bytes\":{bytes},\"seconds\":{elapsed:F2},\"p50_ms\":{At(.5):F3},\"p99_ms\":{At(.99):F3},\"errors\":{errors},\"first_error\":\"{firstError?.Replace('"', '\'')}\"}}"));
return 0;
