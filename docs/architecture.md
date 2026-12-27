# Architecture

For people who want to change the code or decide whether to trust it. Every project in `src` has a README with what it trusts, which limits it enforces and what it must not do.

## In short

- **One process, many threads.** Several processes were [measured](benchmarks/process-model-results.md): they used more memory and made limits inexact.
- **Our own HTTP engine,** not Kestrel. [The comparison](benchmarks/engine-comparison-results.md) has the numbers.
- **Encryption comes from the system** through .NET's `SslStream` and `System.Net.Quic`: OpenSSL on Linux, Schannel on Windows, MsQuic for HTTP/3. [Why](benchmarks/encrypted-connections.md).
- **Native AOT:** one program that needs no .NET installation, and cannot load code while it runs.
- **No packages** in anything that ships. Tests use xunit.
- **Applications never run in the web server.** PHP has its own processes and accounts, started by a separate program.

## The layers

A project may use only projects of lower layers. The build checks this with the table in `Directory.Build.targets`.

| Layer | Projects | Task |
|---|---|---|
| 0 | [Core](../src/Foundation/NETWebServer.Core/README.md) | Buffers, memory budget, text |
| 1 | [Platform](../src/Foundation/NETWebServer.Platform/README.md), [Configuration](../src/Foundation/NETWebServer.Configuration/README.md), [Store](../src/Foundation/NETWebServer.Store/README.md) | System calls, the configuration language, counters for limits |
| 2 | [Logging](../src/Foundation/NETWebServer.Logging/README.md), [Net](../src/Http/NETWebServer.Net/README.md), [Platform.Process](../src/Foundation/NETWebServer.Platform.Process/README.md), the protocols: [HTTP/1](../src/Protocols/NETWebServer.Protocols.Http1/README.md), [HTTP/2](../src/Protocols/NETWebServer.Protocols.Http2/README.md), [CGI](../src/Protocols/NETWebServer.Protocols.Cgi/README.md), [DNS](../src/Protocols/NETWebServer.Protocols.Dns/README.md), [JWT](../src/Protocols/NETWebServer.Protocols.Jwt/README.md), [Preface](../src/Protocols/NETWebServer.Protocols.Preface/README.md) | Sockets, logs, and parsers that only turn bytes into results |
| 3 | [Net.Tls](../src/Http/NETWebServer.Net.Tls/README.md), [HTTP/3](../src/Protocols/NETWebServer.Protocols.Http3/README.md), [Php.Contracts](../src/Php/NETWebServer.Php.Contracts/README.md) | Encryption, and what both programs know about PHP pools |
| 4 | [Http](../src/Http/NETWebServer.Http/README.md), [Upstream](../src/Proxy/NETWebServer.Upstream/README.md), [Cache](../src/Proxy/NETWebServer.Cache/README.md) | Requests and locations, groups of servers, stored responses |
| 5 | [Http.Server](../src/Http/NETWebServer.Http.Server/README.md), [Proxy](../src/Proxy/NETWebServer.Proxy/README.md) | Connections of clients, passing requests on |
| 6 | [StaticFiles](../src/Http/NETWebServer.Http.StaticFiles/README.md), [Compression](../src/Http/NETWebServer.Http.Compression/README.md), [Rewrite](../src/Http/NETWebServer.Http.Rewrite/README.md), [Access](../src/Http/NETWebServer.Http.Access/README.md), [Gateway](../src/Http/NETWebServer.Http.Gateway/README.md), [Metrics](../src/Http/NETWebServer.Http.Metrics/README.md), [StreamProxy](../src/Proxy/NETWebServer.StreamProxy/README.md) | Features. They do not know each other |
| 7 | [Server](../src/Hosts/NETWebServer.Server/README.md), [PhpHost](../src/Hosts/NETWebServer.PhpHost/README.md) | The two programs |

## The way of a request

```text
client
  |  accept          limits: connections_per_client, worker_connections, memory_budget
  |  TLS             certificate chosen by name; HTTP/1.1 or HTTP/2 agreed. HTTP/3 comes over QUIC
  |  parse           one strict reading; anything ambiguous ends here with 400
  |  server          by address and server_name
  |  rewrite         return, rewrite, set, if of the server
  |  location        the settings for this request are now fixed
  |  rewrite         the same of the location
  |  limits          those that do not depend on the user
  |  access          allow, deny, then passwords, keys and tokens
  |  limits          those that depend on the user
  |  answer          file, cache, server behind the proxy, PHP, or metrics
  |  filters         headers, compression
  v  log             after the response has been sent
```

A request keeps the configuration with which it began, also when a reload happens in the meantime.

## Rules in the code

Tests check these, so breaking one fails the build.

| Rule | Why |
|---|---|
| Native calls and `unsafe` only in the `Platform` projects | Memory errors can only be there |
| No static fields that change | Tests can run several servers in one process, and nothing leaks between requests |
| No settings from environment variables | The configuration is the only place to look |
| The web server cannot start processes | An attacker in it cannot either |
| Every buffer is counted against `memory_budget` | Memory has a limit |
| Parsers use no sockets, files, threads or clock | They can be tested with random input |
| No packages in `src` | Nobody else's update can change the server |

## Where to look

| Question | Place |
|---|---|
| Which directives exist? | `Features.cs` in `NETWebServer.Server`, and the class of each feature |
| How is a new directive made? | A `DirectiveSpec` in the class of its feature, with its blocks and what it does. Then a row in [directives](directives.md): a test asks for it |
| A new message? | `LogEvent` in `NETWebServer.Logging`, and a row in [messages](messages.md) |
| What was tried and dropped? | [Spikes](spikes/01-aot-linux.md) and [benchmarks](benchmarks/README.md) |
