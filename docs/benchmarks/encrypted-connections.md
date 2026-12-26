# Encrypted connections: .NET's TLS and QUIC next to nginx

Measured on 25 December 2026. The question was whether .NET's own `SslStream` (TLS) and `System.Net.Quic` (HTTP/3) are good enough for NETWebServer, or whether OpenSSL and MsQuic should be called directly.

**Decision (2026-12-25): .NET's classes are kept.** A new encrypted connection costs 24 to 48 % more processor time than with nginx, and over HTTP/3 about the same. Browsers show no difference. Calling OpenSSL directly would save about 13 % on small requests and up to 17 KB for each waiting connection, and in exchange every fix of a security hole in that code would be ours to make.

| Target | Result | |
|---|---|---|
| 10,000 waiting TLS connections on Windows: at most 180 MB | 142 MB | Met |
| The same on Linux: at most 350 MB | 412 MB; 344 to 353 MB with clients that use classic keys | **Missed by 18 %** with current browsers |
| Faster than nginx for Windows | 2 to 26 times | Met |
| Small static files on Linux: at least 70 % of nginx | 48 % over TLS | **Missed**, but not because of TLS (see below) |

## What was tested

- **Load:** server and client on two virtual machines with 8 processors each, in one network. Linux: Ubuntu 26.04 and nginx 1.28.3 with OpenSSL. Each server was limited to 4 processors. Windows: Server 2019 and nginx 1.31.11 for Windows, no limit. The same certificate (ECDSA P-256), files and access log for both. Medians of three rounds of 8 seconds; the QUIC connections were measured for 10. The tool is in [bench/encrypted](../../bench/encrypted/README.md).
- **Browsers:** Chrome 159 and Firefox 162, without a window, on eight machines with Windows 10, Server 2019, Ubuntu, Debian and Fedora. The checks are in [tests/browsers](../../tests/browsers/README.md).

## Browsers

**Both browsers reached HTTP/3, HTTP/2 and HTTP/1.1 on every system, and all checks passed in 279 of 280 runs** (downloads, uploads, 300 files at once, slow readers, cookies, WebSocket, server-sent events, pauses, cancelled downloads).

| Run | Server and protocol | Browser runs | Clean |
|---|---|---:|---:|
| First, all combinations | HTTP/3 on three Linux systems; HTTP/2 on Debian, Windows 10 and Server 2019; HTTP/1.1 on Fedora and Server 2019 | 128 | 128 |
| Last build | HTTP/3 on Debian, Fedora and Ubuntu; HTTP/2 on Debian, Windows 10 and Server 2019; HTTP/1.1 on Fedora and Server 2019 | 152 | 151 |

In the one failed run Chrome dropped all its requests about 4 seconds after its start and at once connected again, on a machine that ran ten browsers. The server had not ended anything. A new Chrome changes how it checks certificates at about that time, and this is the likely reason. The checks now start later, and 112 of 112 runs after that were clean.

Speed in the browser, medians of two runs on Windows and on Linux:

| | NETWebServer, HTTP/3 | nginx 1.26, HTTP/3 | NETWebServer, HTTP/2 |
|---|---:|---:|---:|
| One small request, Chrome | 1.7–1.8 ms | 1.6–1.7 ms | 1.7–1.8 ms |
| One small request, Firefox | 2.5–3.3 ms | 2.2–2.8 ms | 2.1–2.6 ms |
| 300 files at once, Chrome | 277–316 ms | 299 ms; 3 of 4 runs failed | 242–284 ms |
| 300 files at once, Firefox | 309–407 ms | 313–376 ms | 291–382 ms |
| 50 MB, Chrome | 80–89 MB/s | 56–58 MB/s | 114–121 MB/s |
| 50 MB, Firefox | 74–114 MB/s | 64–132 MB/s | 80–138 MB/s |

The browser is the slowest part in all of these.

### Two problems found and fixed

Both appear when a server ends a connection, for example after a reload or after `keepalive_requests`. nginx has them too.

1. **Chrome fails a request that it starts at the moment when it is told that the connection ends,** and does not repeat it. Under steady requests over HTTP/3, 6 of 6 runs failed, with nginx as well. That is also why nginx failed above. NETWebServer now ends a busy connection only in a moment without new requests: 6 of 6 runs clean.
2. **Firefox loses the rest of a download that the page has not read yet when the server closes the connection.** With reloads every 2 seconds, 11 of 96 slow downloads were cut off; with nginx 18 of 80. NETWebServer now gives the browser 5 seconds to close first: 0 of 166, over 556 reloads.

## Linux

### New connections

One small request for each connection.

| Case | Connections/s | nginx | CPU for each | nginx | p99 | nginx |
|---|---:|---:|---:|---:|---:|---:|
| TLS 1.3, new | 3,161 | 3,596 | 1,231 µs | 994 µs | 6.7 ms | 5.5 ms |
| TLS 1.3, resumed | 3,510 | 4,271 | 1,111 µs | 873 µs | 6.3 ms | 4.6 ms |
| TLS 1.2, new | 4,036 | 4,588 | 956 µs | 715 µs | 5.5 ms | 4.6 ms |
| TLS 1.2, resumed | 6,372 | 8,796 | 612 µs | 413 µs | 3.6 ms | 2.1 ms |
| QUIC, new, without a request | 2,591 | 701 ¹ | 1,132 µs | 1,239 µs | 43 ms ² | 9 ms |

¹ nginx answered from only one of its workers here, so compare the CPU and not the rate.
² With the limit set as processor time, see [limits](#limits-found). Its rate was then 2,423 at 1,517 µs.

**While 16 processes start handshakes and give up** (TLS 1.3), a normal visitor waits 5.8 ms, 1 % of the time more than 8.5 ms (nginx 5.1 and 7.1 ms). Nobody was refused. The server's memory stayed at 57 MB.

### Data

| Case | Requests/s | nginx | nginx with kernel TLS | CPU for each | nginx | nginx with kernel TLS |
|---|---:|---:|---:|---:|---:|---:|
| 1 KB, HTTP/1.1 | 30,800 | 64,300 | 46,100 | 129 µs | 63 µs | 88 µs |
| 1 KB, HTTP/2 | 45,600 | 67,300 | | 80 µs | 53 µs | |
| 1 KB, HTTP/3 | 33,600 | 63,100 | | 107 µs | 42 µs | |

| Case | MB/s | nginx | nginx with kernel TLS | CPU for each GB | nginx | nginx with kernel TLS |
|---|---:|---:|---:|---:|---:|---:|
| 50 MB, HTTP/1.1 | 1,290 | 1,870 | 2,431 | 3.1 s | 2.2 s | 1.6 s |
| 50 MB, HTTP/2 | 1,108 | 1,496 | | 3.7 s | 2.5 s | |
| 50 MB, HTTP/3 | 764 | 484 | | 5.4 s | 7.3 s | |

**Why small files take twice as long is not TLS.** Without encryption a request takes 89 µs and with nginx 47 µs (67 µs since then, see [static-files.md](static-files.md)). TLS adds about 33 µs and with nginx about 16 µs. Most of the rest is opening and checking the file each time; that belongs to the performance pass.

### Memory for each waiting connection

| The connection has served | NETWebServer | nginx |
|---|---:|---:|
| 1 KB, TLS 1.3 | 38 KB | 29 KB |
| 1 KB, TLS 1.3 with a classic key (P-256) | 32 KB | not measured |
| 1 KB, TLS 1.2 | 29 KB | not measured |
| 64 KB, TLS 1.3 | 55 KB | 30 KB |
| 64 KB, TLS 1.2 | 46 KB | 22 KB |
| HTTP/3 | 34–54 KB | 99 KB |

**It was 61 KB before this test.** .NET never sets the OpenSSL option that frees two buffers of 16 KB while a connection waits. NETWebServer now sets it, through OpenSSL's public functions. The memory of many closed connections also goes back to the system now: 75 MB remain after 10,000 connections, where it was over 600 MB.

What is left:

- **About 6 KB is the key of the new exchange that is safe from quantum computers** (ML-KEM), which current browsers use. OpenSSL keeps it, for nginx as well. The target dates from before it was common.
- **Up to 17 KB is a buffer between .NET and OpenSSL** that grows with the largest record sent and stays. Only .NET could free it. It counts in the server's memory limit.

## Windows Server 2019

TLS 1.2 only, because this Windows has no TLS 1.3. nginx for Windows uses a single worker, and its developers call it a beta.

| Case | NETWebServer | nginx | CPU for each | nginx |
|---|---:|---:|---:|---:|
| New connections/s | 1,899 | 254 | 1,131 µs | 3,899 µs |
| Resumed connections/s | 2,964 | 997 | 1,093 µs | 970 µs |
| 1 KB, requests/s | 5,618 | 2,584 | 665 µs | 385 µs |
| 50 MB, MB/s | 1,247 | 49 | 4.5 s/GB | 20.8 s/GB |
| Memory for each waiting connection | 12.5 KB | 16 KB ¹ | | |

¹ With 900 connections; it accepts no more than about 1,000.

During the flood of handshakes a visitor waited 12 ms, 1 % of the time more than 26 ms (nginx 57 and 66 ms).

**1 KB files take five times the processor time of Linux.** Antivirus software was active on this machine and checks each file that is opened, for both servers. How much of the time that explains has not been measured.

## Windows Server 2022

With TLS 1.3 and HTTP/3, on a virtual machine with 4 processors, so do not compare it with the tables above. nginx 1.31.11 for Windows, which has a single worker. Antivirus software was active.

| Case | NETWebServer | nginx |
|---|---:|---:|
| New connections/s, TLS 1.3 | 1,011 | 211 |
| Resumed connections/s, TLS 1.3 | 1,324 | 406 |
| New connections/s, TLS 1.2 | 1,025 | 245 |
| New connections/s, QUIC | 1,891 | |
| 1 KB, HTTP/1.1, requests/s | 5,571 | 2,677 |
| 1 KB, HTTP/2, requests/s | 6,071 | |
| 1 KB, HTTP/3, requests/s | 5,414 | |
| 50 MB, HTTP/1.1, MB/s | 777 | 47 |
| 50 MB, HTTP/2, MB/s | 718 | |
| 50 MB, HTTP/3, MB/s | 548 | |
| Memory for each waiting connection, TLS 1.3 | 10 KB | |
| Memory for each waiting connection, HTTP/3 | 41 KB | |
| A visitor during a flood of handshakes, median and p99 | 15 and 28 ms | 70 and 84 ms |

Windows does part of each handshake in a process of its own (`lsass`). Its processor time is not in the figures for Windows in this document. Over all cases of HTTP/1.1 here it used about 130 s, and NETWebServer itself 270 s.

**Browsers:** Chrome and Firefox on nine machines, against the server as a Windows service: 126 of 126 runs were clean (HTTP/3, HTTP/2 and HTTP/1.1).

## Limits found

- **Do not confine a server with HTTP/3 to some of the machine's processors** (`AllowedCPUs`, `taskset`, `docker --cpuset-cpus`). MsQuic prepares itself for all of them, and with 64 new connections at a time more than 1 % of them then took a second longer. A limit on processor time (`CPUQuota`, `docker --cpus`) has no such effect: p99 was 43 ms.
- **HTTP/3 does not work for clients behind the UDP ports 1900, 5353 and 11211,** and a few below 1024. MsQuic ignores them because they are known from reflection attacks. Browsers use HTTP/2 then.

## Choices

| | Security fixes come from | What it would bring |
|---|---|---|
| **.NET's classes (now, recommended)** | .NET and the operating system | |
| OpenSSL called directly on Linux | OpenSSL from the system, but the code around it is ours | An estimated 17 µs for each small request (13 %), up to 17 KB for each waiting connection, kernel TLS for large files |
| OpenSSL shipped for Windows | **Us**, with a new release for each OpenSSL fix | TLS 1.3 on Windows 10 and Server 2019 |
| MsQuic called directly | MsQuic, but the code around it is ours | Less work for small HTTP/3 responses. Not estimated |

None of the direct versions was built. The savings for OpenSSL are estimates from the figures above.

## Not tested

- An HTTP/3 server on Windows 11 with other machines as clients. On Server 2022 it is tested, see above.
- Browsers with a window, mobile browsers, and Safari.
- Real networks with loss and delay.
