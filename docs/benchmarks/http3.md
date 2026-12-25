# HTTP/3 compared with nginx

Newer figures, from two machines and with browsers, are in [encrypted-connections.md](encrypted-connections.md).

Measured on 2026-12-25 on one virtual machine with Debian 13 and 4 processors. Client and server share it, so only compare the rows with each other. nginx is version 1.26.3 with `reuseport` and one worker for each processor. The client is .NET's `HttpClient`, which takes up about half of the machine. Two runs of 8 seconds each; the table has their mean.

| Case | Server | Requests/s | Server CPU for each request | p50 | p99 |
|---|---|---|---|---|---|
| 1 KB, HTTP/3, 16 connections with 16 requests | NETWebServer | 14,900 | 131 µs | 16.0 ms | 39 ms |
| | nginx | 22,000 | 52 µs | 10.8 ms | 28 ms |
| 1 KB, HTTP/2, the same | NETWebServer | 20,100 | 102 µs | 11.6 ms | 31 ms |
| | nginx | 28,000 | 61 µs | 8.0 ms | 27 ms |
| 10 MB, HTTP/3, 4 connections with 2 requests | NETWebServer | 23 (244 MB/s) | 85 ms | 342 ms | 511 ms |
| | nginx | 15 (157 MB/s) | 103 ms | 476 ms | 840 ms |
| 10 MB, HTTP/2, the same | NETWebServer | 25 (257 MB/s) | 70 ms | 296 ms | 718 ms |
| | nginx | 29 (297 MB/s) | 54 ms | 264 ms | 671 ms |

Memory for each of 500 idle connections: 58 and 72 KB over HTTP/3 in two runs, nginx 98 KB. Over HTTP/2: 54 to 65 KB, nginx 31 KB.

- **Small responses cost about 2.5 times the CPU of nginx.** The way through MsQuic and .NET has more steps for each request than for each byte.
- **Large responses are faster than with nginx 1.26,** and use less CPU.
- Nothing has been tuned for HTTP/3 yet.
