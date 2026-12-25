# NETWebServer.Http.Server

HTTP/1.1 and HTTP/2 connections: reading requests, bodies, keep-alive, timeouts and writing responses.

- **Input trusted:** none. Parsing is done by `NETWebServer.Protocols.Http1` and `NETWebServer.Protocols.Http2`.
- **Limits enforced:** head size and time, body size and a minimum body rate, send time, requests per connection, and how much unread body is thrown away before closing.
- **Memory:** a waiting connection holds no buffer and no request object.
- **After any framing error the connection is closed.** It is never used for another request.

## HTTP/2

`Http2Session` is one connection. One flow reads, one writes (the pump), and each request has its own; one lock protects what they share. The lock is never held during input, output or the work of a handler.

- **A stream counts until its handler has stopped,** not only until the client ends it.
- **Frames without a purpose cost points,** which come back with time. A connection without points is closed.
- A handler waits until its data is copied into the output buffer, so a slow client never makes data pile up.
- What this protects against is in [docs/http2.md](../../../docs/http2.md).
