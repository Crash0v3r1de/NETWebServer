# NETWebServer.Http.Server

HTTP/1.1, HTTP/2 and HTTP/3 connections: reading requests, bodies, keep-alive, timeouts and writing responses.

- **Input trusted:** none. Parsing is done by `NETWebServer.Protocols.Http1`, `NETWebServer.Protocols.Http2` and `NETWebServer.Protocols.Http3`.
- **Limits enforced:** head size and time, body size and a minimum body rate, send time, requests per connection, and how much unread body is thrown away before closing.
- **Memory:** a waiting connection holds no buffer and no request object.
- **After any framing error the connection is closed.** It is never used for another request.

## HTTP/2

`Http2Session` is one connection. One flow reads, one writes (the pump), and each request has its own; one lock protects what they share. The lock is never held during input, output or the work of a handler.

- **A stream counts until its handler has stopped,** not only until the client ends it.
- **Frames without a purpose cost points,** which come back with time. A connection without points is closed.
- A handler waits until its data is copied into the output buffer, so a slow client never makes data pile up.
- What this protects against is in [docs/http2.md](../../../docs/http2.md).

## HTTP/3

`Http3Connection` is one connection. QUIC keeps its streams apart, so each request reads and writes its own without a common lock. `StreamExchange` and `StreamRequestHead` are shared with HTTP/2, so both follow the same rules for headers and bodies.

- **The same points as for HTTP/2** limit requests that are opened and reset, and frames without a purpose.
- **A connection ends in steps:** the client is told to open no more requests, then which was the last, and gets time to read that. Requests on their way are not lost.
- **No header tables,** so no request depends on another and nothing is kept between them.
- How to use it is in [docs/http3.md](../../../docs/http3.md).
