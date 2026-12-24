# HTTP engine comparison: tests and results

Results of the first milestone's tests, 24 December 2026. Three engines were compared:

- **NETWebServer:** this project's own HTTP engine on its own socket layer.
- **Kestrel:** the web server of ASP.NET Core.
- **Hybrid:** this project's HTTP parser and connection code on Kestrel's socket layer.

## Result

**Kestrel is ruled out as the engine of this project, because of security.** It accepts 10 of the 37 malformed or ambiguous requests that this project requires a server to refuse. NETWebServer and the hybrid refuse all 37.

The performance results do not change that decision:

- **NETWebServer used less memory in every test:** 13 MB against Kestrel's 35 MB at full load, and 1.8 KB against 8.4 KB for each idle connection.
- **It handled more requests on 2 and 4 processors.** On 1 processor Kestrel was 15% faster.
- **Kestrel's slowest responses were faster at 180,000 requests per second.** Up to 120,000 the two were about equal.

> **These are development results.** All programs ran on one computer in WSL, and most tests ran once for a few seconds. Small differences mean nothing. The security results do not depend on speed or hardware.

## Security issues with Kestrel

![Requests handled as required: NETWebServer 42 of 42, Kestrel 32 of 42, hybrid 42 of 42](images/security-checks.svg)

Each engine got 42 checks: 37 requests that must be refused, 4 unusual but valid requests that must work, and one check that the engine still answers afterwards. Kestrel failed 10, with the same result in both forms tested. It did not crash, hang or refuse a valid request.

### Why it matters

This server will often stand between clients and other servers. If two servers disagree about where a request ends, an attacker can hide a second request inside the first. This is **request smuggling**. It can get around access rules, poison a cache, or attach an attacker's request to another user's connection.

The defence is to refuse anything that two servers could read differently. Kestrel is more tolerant than that.

### The requests Kestrel accepted

"Reused" means that Kestrel also answered the next request on the same connection. RFC 9112 is the HTTP/1.1 standard.

| Request | Connection | What RFC 9112 says | Risk |
|---|---|---|---|
| `Content-Length: +1` | **Reused** | **Must be refused** with 400 and the connection closed (6.3) | Another server may read a different length |
| `Transfer-Encoding: gzip, chunked` | **Reused** | Should be answered with 501 if the server does not decode gzip (6.1) | The application gets data that is still compressed, and checks may be bypassed |
| `Transfer-Encoding: chunked` sent twice | **Reused** | A client must not send it (6.1) | Servers may count one or two layers |
| Line feed without carriage return after the request line | **Reused** | A server may accept it (2.2), but warns of smuggling with tolerant parsing (3) | Servers may see different lines |
| The same after a header | **Reused** | As above | A header can be visible to only one of two servers |
| The same as the end of the headers | **Reused** | As above | Servers may disagree about where the body starts |
| The same in the trailers | **Reused** | As above | Servers may disagree about where the request ends |
| `Content-Length`, then `Transfer-Encoding` | Closed | May be processed, but "ought to be handled as an error" (6.3) | The classic smuggling request |
| `Transfer-Encoding`, then `Content-Length` | Closed | As above | As above |
| `Transfer-Encoding` in HTTP/1.0 | Closed | Must be treated as faulty and the connection closed afterwards (6.1) | An older server in front may not understand it |

### How serious this is

- **Two cases go against the standard:** the signed `Content-Length`, which breaks a "must", and the undecoded `gzip`, which breaks a "should". The standard allows or tolerates the other eight. This project's rules are stricter on purpose.
- **Kestrel closes the connection in the three `Transfer-Encoding` conflicts**, as the standard requires. That stops the simplest attacks on Kestrel itself.
- **These tests did not carry out an attack.** They show that Kestrel accepts requests that smuggling relies on. Whether an attack works also depends on the other server.
- **Kestrel refused the other 27**, including different `Content-Length` values, an unusual `Transfer-Encoding`, spaces before a colon, and bad chunk sizes.

Checking requests again after Kestrel would not be enough: the application no longer sees every original byte, such as which line endings were used.

The cases are in [SecurityCheck.cs](../../bench/NETWebServer.Bench.Runner/SecurityCheck.cs). To repeat them, run `compare-engines` with `-Security` (`--security` on Linux).

## Under attack

![Latency of normal requests and peak memory during slow headers, a connection flood and oversized headers](images/attacks.svg)

Each attack ran for a few seconds beside normal traffic. **No normal request failed on any engine.**

- **Connection flood:** 8 clients connected and left as fast as they could. The slowest 1% of normal requests took 0.6 ms or more with NETWebServer, 55 ms or more with Kestrel.
- **Oversized headers:** NETWebServer used more processor time than Kestrel (2.0 against 1.4 ms per normal request) and less memory.
- **Slow headers:** 200 clients never finished their request. All engines stayed under 1 ms.

The number of attack attempts was not fixed, so an engine that turns attackers away faster also gets more of them.

## Performance

### Request rate

![Highest request rate for four kinds of request](images/throughput.svg)

NETWebServer was fastest in all four. The gap is clear for new connections and 100 KB responses. For uploads, 311,000 against the hybrid's 307,000 is no difference.

With 16 requests sent at a time, the hybrid (2.34 million per second) and NETWebServer (2.30 million) were ahead of Kestrel (1.80 million).

### Scaling

![Highest request rate on 1, 2 and 4 processors](images/scaling.svg)

NETWebServer is slowest on 1 processor and fastest on 4. The load tool shared the computer's 8 processors, so the figures for 4 may be limited by it.

### Processor time

![Processor time per request for four kinds of request](images/cpu.svg)

NETWebServer and Kestrel use the same time for a browser-like request. NETWebServer needs about half for 100 KB responses.

### Memory

![Peak memory and memory per idle connection](images/memory.svg)

NETWebServer allocated about 0.5 bytes per browser-like request, Kestrel about 1,030. NETWebServer and the hybrid had no garbage collections in that test; Kestrel had about 43 in three seconds.

### Latency

![99th percentile latency at 60,000, 120,000 and 180,000 requests per second](images/latency.svg)

| Median p99 of 6 runs | NETWebServer | Kestrel | Hybrid |
|---|---|---|---|
| 60,000 requests per second | 0.23 ms | 0.27 ms | 0.31 ms |
| 120,000 | 0.90 ms | 0.84 ms | 0.98 ms |
| 180,000 | 2.64 ms | **1.58 ms** | 4.44 ms |

**Close to full load, NETWebServer's latency is less steady than Kestrel's.** At 90% of its own maximum its p99 was 26 to 48 ms, against 2 to 20 ms for Kestrel. Its rate was also 28% higher in that test, so the two are not directly comparable. One chunked upload test at an equal rate also favoured Kestrel: 1.5 against 17 ms. A separate small test client in C showed the opposite at 180,000 requests per second. This needs a test on real hardware.

## Tests that were run

| Test | Result |
|---|---|
| Automated tests, Linux | 434 passed |
| Automated tests, Windows | 426 passed, 8 skipped (see below) |
| Tests of the published native program | 5 of 5 on each system |
| Malformed requests, Linux | NETWebServer 42 of 42, hybrid 42 of 42, Kestrel 32 of 42 |
| Fuzzing of the parsers | 90 minutes, about 1.7 billion inputs, no failure |
| Security review of the engine, two rounds | 17 findings, all fixed, plus 5 follow-ups fixed afterwards. One could show a client's request in another client's log entry. Fixed and covered by tests |
| 10,000 idle connections | 22 MB added on Linux, 27 MB on Windows (goal: at most 40 MB) |
| Performance comparison, Linux | This document. No errors, no run thrown out |
| Overload to 150% for 2 seconds | All recovered: NETWebServer after 1.7 s, Kestrel 1.9 s, hybrid 2.3 s |

### Not tested, or not reliable yet

- **Windows performance is left out.** Security software on the test computer altered local HTTP traffic and limited every engine to about 15,000 requests per second. It is also why 8 Windows tests are skipped.
- Two separate computers, and Linux outside WSL
- The planned 24 hours of fuzzing
- Windows 10 and Windows Server 2019
- A full disk or low memory on Windows
- TLS, HTTP/2 and HTTP/3, which do not exist here yet
- nginx as a reference

## How it was measured

| | |
|---|---|
| Computer | Intel Core i9-14900KF, Ubuntu 24.04 in WSL with 8 logical processors and 15.6 GB of memory |
| Engines | .NET 10.0.15, native AOT, workstation garbage collector, limited to 2 processors unless stated |
| Load | 64 connections in most tests, 3 seconds per run. The browser-like test ran 3 times, others once |
| Tools | `bombardier` for most highest rates; the built-in client for pipelining, uploads, latency and attacks |
| Form | Full request pipeline. The latency graph uses the bare form, with 6 runs of 5 seconds, beside 1 slow client in half of them |

An earlier version of the built-in client added its own pauses to the latency of every engine. It was rewritten, and nothing here comes from the old version. How to run the tests is in [README.md](README.md).
