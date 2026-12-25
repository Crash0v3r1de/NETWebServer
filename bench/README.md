# bench

Compares our HTTP engine with Kestrel, a hybrid of the two, and nginx. How to run a test is in [docs/benchmarks](../docs/benchmarks/README.md).

**Nothing in this folder ships.** It is the only place that may reference ASP.NET Core.

| Project | Purpose |
|---|---|
| `NETWebServer.Bench.Common` | What every subject shares: configuration, endpoints, counters, the conversation with the runner |
| `NETWebServer.Bench.Engine` | What the forms with our pipeline share |
| `NETWebServer.Bench.Own` | Subject: our engine on our sockets |
| `NETWebServer.Bench.Hybrid` | Subject: our HTTP code on Kestrel's sockets |
| `NETWebServer.Bench.Kestrel` | Subject: Kestrel, started directly |
| `NETWebServer.Bench.Runner` | `nws-bench`: starts subjects and load tools, both machine roles, collects results |
| `NETWebServer.Bench.Report` | Statistics, decision rules and report |
| `NETWebServer.Bench.Tests` | Unit tests |

`bench.conf` is the full test, `quick.conf` the short one, `requests/` the requests they send.

## The subject contract

A subject is one program for one engine, named `nws-bench-<name>`.

**Command line:** `nws-bench-<name> -c subject.conf`

**`subject.conf`,** read by `SubjectSettings`. The runner writes it, with the same limits for every subject:

```nginx
listen 127.0.0.1:18080;
form bare;                  # or integrated
processors 4;               # 0 is all

request_header_max 32k;     # request line and headers together
header_count_max 100;
header_timeout 10s;         # for complete headers
keepalive_timeout 75s;
body_max 64m;
connections_max 100000;     # more are closed at once
backlog 4096;
```

**Endpoints.** Bodies come from `Endpoints`, so that every subject sends the same bytes.

| Request | Answer |
|---|---|
| `GET /` | 200, `Hello, World!` (13 bytes) |
| `GET /1k`, `/100k`, `/10m` | 200, fixed text of 1,024, 102,400 or 10,485,760 bytes |
| `POST /upload` | 200, the number of body bytes in decimal. The whole body is read, with known length or chunked |
| Anything else, and a known path with another method | 404, no body |

- Every 200 has exactly these headers: `Content-Length`, `Content-Type: text/plain`, `Date`. A 404 has `Content-Length: 0` and `Date`.
- No `Server` header, and no `Connection` header unless HTTP requires it.
- Bodies over 64 KB are written in slices of `Endpoints.WriteSlice`, waiting for each.

**Standard output:** `READY <address>:<port>` once connections are accepted, then one line for each command.

| Standard input | Answer |
|---|---|
| `counters` | One line of JSON, the `Counters` record |
| `gc` | `OK`, after a full, compacting, blocking collection |
| `quit`, or the end of the input | None; a clean stop |

**Exit codes:** 0 stopped as asked, 1 failed, 2 wrong command line, 3 this form is not supported (the runner leaves it out with a note). Error text goes to standard error.

`SubjectProgram.RunAsync` does everything except the endpoints and the limits.

### Adding a subject

1. Create `NETWebServer.Bench.<Name>` with `<AssemblyName>nws-bench-<name></AssemblyName>`, `<OutputType>Exe</OutputType>` and `<PublishAot>true</PublishAot>`. Reference `NETWebServer.Bench.Common` and the engine. The project file of `NETWebServer.Bench.Own` is the example. Do not set garbage collector or AOT options there: `Directory.Build.props` sets them for all.
2. Implement `ISubject`: `StartAsync`, `StopAsync` and `Connections`, applying every limit in `SubjectSettings`. Answer from `Endpoints.Find`, by text or by bytes.
3. In `Program.cs` give `SubjectProgram.RunAsync` a function that picks the form. For a form that does not exist, throw `FormNotSupportedException`.
4. Add the name to the lists in `compare-engines.ps1`, `compare-engines.sh` and `LocalSubjectHost.Available`, and a `subject` line to `bench.conf` and `quick.conf`.
5. Run the scripts with `-Security`, then with `-Quick -Subjects <name>,kestrel`.

## Load tools

Every figure in the results names the tool that produced it.

| Tool | Used for |
|---|---|
| `oha` 1.17.0 | The highest rate. Checks latency at a fixed rate, with `--latency-correction` |
| `bombardier` 1.2.6 | Checks the highest rate, or measures it where `oha` is missing; `raw` is then the check. It has no latency correction, so it is never used at a fixed rate |
| `raw`, built into the runner | Latency at a fixed rate, pipelining, chunked uploads, mixed traffic, overload, idle connections, slow clients and attacks |

**Why `raw` measures latency.** Both `oha` and `raw` count from the time a request should have been sent. But on Windows `oha` sends in bursts, because its timer is coarse, and the wait for the timer becomes part of the latency. At 7,300 requests per second on one machine it reported a p99 of 10 ms where `raw`, which sends evenly, reported 1 ms. That hides any difference between engines below 10 ms. `latency_tool oha;` in the definition swaps the two. The report shows both and marks a difference over 5%.

**When two tools disagree about the highest rate,** first look for a limit in the tool, but it can also be the engine. How requests arrive matters: some tools send them in bursts, others one by one, and an engine can need much more CPU for one than for the other.

**How `raw` works.** Each of its threads owns some connections, sends their requests on time and keeps asking for answers without sleeping or using .NET's thread pool. Its first version did use the thread pool, and its own pauses of up to 80 ms were counted as latency of the engine, most of all for engines that answered quickly. Because the threads never sleep, processor use says nothing about how close this client is to its limit. It reports `client_work_share` instead, and a run above 70% is thrown out.

**On one machine** its threads keep off the processors given to the engine. If the engine may use all of them (`processors 0`), they share, and latency also depends on how the system divides them.

## Malformed requests

`-Security` sends 41 requests to every subject and then checks that it still answers, which makes 42 checks: 37 requests must be refused, 4 are unusual but valid. The list is in `SecurityCheck.cs`. A full run includes it. It is skipped where HTTP traffic is filtered, because the malformed requests would not arrive as sent.

## Notes

- **Processors.** On Linux the runner starts the subject with `taskset`. On Windows the subject sets its own affinity, and the runner sets `DOTNET_PROCESSOR_COUNT` so that .NET sizes its threads to match. Processors are taken in order, so on machines with two threads per core, 4 processors are 2 cores.
- **CPU time.** On Windows the total comes from the cycle counter of the process, because the usual times advance in steps of 15.6 ms. Only the split into user and kernel uses those.
- **Memory.** `privateBytes` is private memory on Windows, and anonymous memory in RAM and swap on Linux. Do not compare the two systems with each other.
- **Program size.** The Kestrel subject contains both forms, so also our pipeline. Its size is not that of Kestrel alone.
- **Connection limit.** The Kestrel subject counts connections itself instead of using `MaxConcurrentConnections`, which does the same work but does not show the number.
- **nginx** needs a program given with `-Nginx`. It cannot count uploaded bytes, so it is left out of uploads, and it always sends a `Server` header.

## One process or several

That test has its own tool: [process-model](process-model/README.md).
