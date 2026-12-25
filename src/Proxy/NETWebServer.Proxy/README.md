# NETWebServer.Proxy

Passes requests to other servers: `proxy_pass`, `proxy_*`, `grpc_pass`, `grpc_*`, `upstream`, `match`, `resolver`, `X-Accel-Redirect`, WebSocket. The folder `Apps` holds what is different for FastCGI, uwsgi, SCGI and memcached; everything else is shared with HTTP. How to use them is in `docs/application-backends.md`, balancing in `docs/load-balancing.md`, the cache in `docs/caching.md`, and HTTP/2 and gRPC in `docs/http2.md`.

- **Input trusted:** the configuration. Both the client's request and the other server's response are untrusted.
- **Nothing is copied through as bytes.** The request head is written new from what was parsed (`ProxyRequest.WriteHead`). Length, encoding and connection headers are always made here from what is really sent, so both servers agree where a request ends.
- **The path** goes out as the client sent it only if every server must read it in the same way. Otherwise the decoded, normalised form that the rules here were checked against is escaped again.
- **Claims about the client** (`X-Forwarded-*`, `X-Real-IP`, `Forwarded`) are removed unless `set_real_ip_from` names the sender. `X-Forwarded-For`, `-Proto` and `-Host` are added without any directive.
- **Memory:** one 16 KB buffer for each direction of a request, or `proxy_buffers` with `proxy_buffering on`. A slow client stops the reading from the other server. An idle WebSocket holds only the small buffer with its request head.
- **gRPC** sends and receives at the same time (`UploadAsync` next to the response). When the response is complete, the rest of the request is not read. Trailers are passed on only here, because only here do clients expect them.
- **Other tries** happen only while nothing was sent to the client, and for requests that may have been carried out only if the method allows it (`proxy_next_upstream`).

- **Parameters for applications** (`Apps/ProxyRequest.Apps.cs`): `CONTENT_LENGTH` is that of the body that follows, configured parameters win over headers, and two headers that become the same parameter are refused.
- **Scripts** are checked before PHP is asked (`Apps/ScriptCheck.cs`): a regular file, inside the document root, with an allowed ending, and not in a folder that `php_deny` names.
- **Cache** (`Caching`): decides what is looked up, stored and sent; `NETWebServer.Cache` keeps it. A response is stored as fast as the server sends it, and each client reads it at its own speed. While a response may be stored, conditions, ranges and headers that change the path or method are not passed on, because the answer must be right for everybody. Of the headers, `Vary` counts with the values that the server really got.
- **PHP pools** (`Php`): `php_pool` becomes a group of servers. Before a managed pool is used, its service, account and access to the private keys are checked. `PoolMonitor` asks pools for their state; they can only answer.

Differences from nginx:

- `proxy_buffering` and `proxy_request_buffering` are off by default. Responses are never written to temporary files.
- `proxy_ssl_verify` is on by default, with the authorities of the operating system, and the server name is always sent.
- HTTP/1.1 and reused connections are the default; `proxy_http_version` can also be `2`, but not `1.0`. `proxy_connect_timeout` is 5 s.
- Only `websocket` is accepted as a protocol to change to. `h2c` would open a way around every rule.
- Headers with an underscore in the name are not passed on unless `underscores_in_headers on`.
- A location such as `/app/` does not redirect `/app` to itself.
- Not supported: `proxy_cookie_*`, `proxy_bind`, `proxy_limit_rate`, `proxy_max_temp_file_size`, `proxy_pass` inside `if`.
- **Must not:** open sockets itself. That is the work of `NETWebServer.Upstream`.
