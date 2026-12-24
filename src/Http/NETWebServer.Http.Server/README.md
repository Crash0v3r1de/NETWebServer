# NETWebServer.Http.Server

HTTP/1.1 connections: reading requests, bodies, keep-alive, pipelining, timeouts and writing responses. HTTP/2 joins it in M6.

- **Input trusted:** none. Parsing is done by `NETWebServer.Protocols.Http1`.
- **Limits enforced:** head size and time, body size and a minimum body rate, send time, requests per connection, and how much unread body is thrown away before closing.
- **Memory:** a waiting connection holds no buffer and no request object.
- **After any framing error the connection is closed.** It is never used for another request.
