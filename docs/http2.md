# HTTP/2

```nginx
server {
    listen 443 ssl;
    http2  on;
    server_name example.com;
    ssl_certificate     example.com.pem;
    ssl_certificate_key example.com.key;
}
```

| Directive | Default | Meaning |
|---|---|---|
| `http2 on;` | off | Clients may use HTTP/2 as well as HTTP/1.1. In `http` or `server` |
| `http2_max_concurrent_streams N;` | 128 | Requests that one connection may have at the same time |

- **With TLS** the client and the server agree on it during the handshake. HTTP/2 needs TLS 1.2 or newer.
- **Without TLS** it works for programs that start with it directly, such as `curl --http2-prior-knowledge`. Browsers do not do that. An upgrade from HTTP/1.1 (`Upgrade: h2c`) is not supported, because it is a known way around the rules of a proxy.
- All servers on one address and port share the choice: the first one decides, as the name of the server is not known yet when a connection begins.
- `listen 443 ssl http2;` was the older way to write it. It is refused with a hint.
- Limits such as `client_max_body_size`, `limit_req`, `keepalive_requests` and the timeouts work for each request, as with HTTP/1.1. `$server_protocol` is `HTTP/2.0`.
- Server push does not exist. Browsers have removed it.
- After a reload, and after `keepalive_requests`, open connections finish their requests and are then closed. The server waits for a moment without new requests for that, up to 10 seconds, because Chrome can lose a request that it starts at the very moment when it is told. The client is told first and gets a round trip to stop, so requests that are on their way are still answered. Then it has 5 seconds to close the connection itself, because Firefox drops what a page has not read yet when the server closes.

## HTTP/2 to the servers behind the proxy

```nginx
location /api/ {
    proxy_http_version 2;
    proxy_pass         https://backend;
}
```

- Everything else about `proxy_pass` stays the same: balancing, other tries, buffering, cache and headers. The default is HTTP/1.1.
- With `https://` the server must agree to HTTP/2 during the TLS handshake; otherwise it counts as failed, and the error log says so. With `http://` the server must accept HTTP/2 from the first byte.
- One connection carries one request at a time, as with nginx, and is used again afterwards. This keeps a failure of one request away from the others. It is therefore not faster than HTTP/1.1; use it for servers that need it.
- WebSocket needs HTTP/1.1 to the server.

## gRPC

```nginx
upstream greeter {
    server 10.0.0.11:5001;
    server 10.0.0.12:5001;
    health_check type=grpc interval=5s;
}
server {
    listen 443 ssl;
    http2  on;
    ssl_certificate     example.com.pem;
    ssl_certificate_key example.com.key;

    location /greet.Greeter/ {
        grpc_pass         grpc://greeter;      # or grpcs:// for TLS to the servers
        grpc_read_timeout 10m;
        client_max_body_size 0;
    }
}
```

All four kinds of calls work, also with messages in both directions at the same time. Messages are passed on when they arrive and are never collected.

| Directive | Meaning |
|---|---|
| `grpc_pass` | `grpc://` or `grpcs://` and a server or an `upstream`. A path is not allowed. Without a scheme it is `grpc://` |
| `grpc_set_header`, `grpc_hide_header`, `grpc_pass_header`, `grpc_ignore_headers`, `grpc_intercept_errors` | As the `proxy_` directives with these names |
| `grpc_connect_timeout`, `grpc_send_timeout`, `grpc_read_timeout` | 5 s, 60 s, 60 s |
| `grpc_next_upstream`, `grpc_next_upstream_tries`, `grpc_next_upstream_timeout` | When another server is tried |
| `grpc_ssl_*` | As `proxy_ssl_*`. Certificates are checked by default |

- **Calls that stay quiet for long** end after `grpc_read_timeout`. Raise it for streams that wait for events.
- **`client_max_body_size` counts all messages of a call together.** Raise it, or set it to 0, for clients that send streams.
- **Another try:** calls are POST requests, so they are repeated only if the server says that it did not begin with them, or could not be reached.
- **The result of a call** is in the trailers and not in the HTTP status, which is nearly always 200. Log it with `$upstream_trailer_grpc_status` and `$upstream_trailer_grpc_message`; other trailers have the same form of name.
- **Errors of the proxy itself** are HTTP statuses such as 502 and 504. Clients translate them, usually to `UNAVAILABLE`.
- gRPC-Web is passed through with `proxy_pass` but not translated.

Tested with the Python library of gRPC 1.51 with all kinds of calls, deadlines, messages of 10 MB, and 5,000 calls at 50 at a time.

## Protection against attacks

Several attacks use frames that cost a client nothing and a server a lot. They need no configuration here:

| Attack | What stops it |
|---|---|
| Rapid Reset (CVE-2023-44487), MadeYouReset (CVE-2025-8671) | A request counts against the limit of the connection until its work has really stopped. A connection may end 100 streams early at once, and then 10 each second. A request that was ended before it began does no work |
| CONTINUATION flood | Headers of a request may come in 17 pieces and use 32 KB, and must arrive within `client_header_timeout` |
| Floods of SETTINGS, PING, PRIORITY, empty DATA and others | 1000 at once, then 100 each second |
| Header compression bombs | The headers are limited after decompression as well |
| Answers that are never read | At most 64 KB of each request body wait in memory; answers are not collected in advance; `send_timeout` applies |

The connection of such a client is closed, and the error log says why at the level `info`. How much each attack costs the server is in [the results](benchmarks/http2-floods.md).
