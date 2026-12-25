# gRPC through the proxy, compared with nginx

Two tests on one Debian 13 machine with 4 processors that ran the load tool, the proxy and the server behind it together. The numbers compare the two proxies with each other. They do not say how fast either is on its own hardware.

## With the gRPC library

Client and server use the Python library (1.51). Both proxies, with their default limits for connections, pass all of these: a single call with metadata, errors with text, an unknown method, a deadline, a message of 10 MB, 1,000 answers to one call, 1,000 messages in one call, a conversation of 200 turns, a call that is quiet for seconds, and 5,000 calls with 50 at a time. Speed is the same (about 1,900 calls each second), because the library is the slowest part.

This test found an error that is fixed: when a busy connection had reached `keepalive_requests`, the body of a request that came too late ended the whole connection, and with it about 50 calls.

## With h2load

32 connections, answers of 5 bytes, 7 seconds of load, three rounds, middle value. nginx 1.26.3 with 4 workers.

| Requests at once on each connection | | Requests/s | Mean | Slowest | CPU for each request |
|---|---|---|---|---|---|
| 1 | NETWebServer | 17,300 | 1.8 ms | 10 ms | 0.14 ms |
| 1 | nginx | 27,300 | 1.1 ms | 49 ms | 0.06 ms |
| 10 | NETWebServer | 16,400 | 19 ms | 52 ms | 0.16 ms |
| 10 | nginx | 35,700 | 8.8 ms | 68 ms | 0.06 ms |

No request failed. **nginx needs less than half of the processor time.** The profile has no single expensive place: 47% is in the server, 41% in the network part of Linux and 11% in the C library. Reducing it belongs to the performance work before 1.0.
