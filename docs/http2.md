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
- After a reload, open connections finish the requests in progress and are then closed. Clients connect again without an error.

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
