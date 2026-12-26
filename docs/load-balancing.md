# Load balancing

An `upstream` block names servers that do the same work. Everything here works for `proxy_pass`, `fastcgi_pass`, `uwsgi_pass`, `scgi_pass` and `memcached_pass`.

```nginx
http {
    upstream app {
        least_conn;
        server 10.0.0.11:8080 weight=3;
        server 10.0.0.12:8080;
        server 10.0.0.13:8080 backup;

        health_check uri=/healthz interval=5s;     # extension
        circuit_breaker errors=50%;                # extension
    }

    server {
        listen 80;
        location / { proxy_pass http://app; }
    }
}
```

## Which server gets the request

| Directive | Meaning |
|---|---|
| (none) | In turn, by weight |
| `least_conn;` | Fewest requests in progress, by weight |
| `least_time header;` or `last_byte` | Usually answers fastest, with its requests in progress taken into account |
| `random;` `random two;` `random two least_time=header;` | Random, or the less busy or faster of two random servers |
| `ip_hash;` | The same server for the same client network (three bytes of an IPv4 address, or a whole IPv6 address) |
| `hash $request_uri;` | The same server for the same key |
| `hash $request_uri consistent;` | The same, and only few keys move when a server is added or removed |

The choices are the same as those of nginx, request by request. `least_time` exists only in the commercial nginx and is not compared. Behind another proxy, `ip_hash` needs `set_real_ip_from`; otherwise every request has the address of that proxy.

## Parameters of `server`

| Parameter | Default | Meaning |
|---|---|---|
| `weight=N` | 1 | Share of the requests |
| `max_conns=N` | no limit | Requests at the same time. With `queue 100 timeout=5s;` in the block, more of them wait |
| `max_fails=N` `fail_timeout=T` | 1, 10s | After N failures the server is left alone for that time. `max_fails=0` turns this off |
| `slow_start=T` | 0 | After it was unavailable, its share grows over this time. Not with `hash`, `ip_hash` and `random` |
| `backup` | | Used only if no other server can be. Not with `hash`, `ip_hash` and `random` |
| `down` | | Never used |
| `drain` | | Gets only clients whose sticky cookie belongs to it |
| `resolve` | | Looks the name up with `resolver` again and again |

**To take a server away without losing anything:** write `drain` (with `sticky`) or `down`, and reload. Requests in progress finish.

## The same server for the same visitor

```nginx
sticky cookie route expires=1h;
```

The client gets a cookie that leads to its server. If that server cannot be used, the client gets another one and a new cookie.

- **Clients cannot choose a server.** The value is a keyed checksum, so nobody can make one or read an address out of it. A client can only keep a value that it was given. Values that are not valid are ignored.
- **The secret is new each time the program starts,** and clients then may move to another server once. To keep it, or to use several load balancers: `key=sticky.key`, a file with at least 32 random bytes that only the web server can read (`openssl rand -out sticky.key 48`).
- Other parameters: `domain=`, `path=` (default `/`), `samesite=strict|lax|none` (default `lax`), `secure`. `HttpOnly` is always set, and `Secure` whenever the client uses TLS. With `expires=` the cookie is sent with every response, so its time starts again.
- `$upstream_sticky_status` is `NEW`, `HIT` or `MISS`.

## Health checks

```nginx
match good {
    status 200-399;
    header Content-Type ~ json;
    body   ~ "\"state\": *\"ok\"";
}
upstream app {
    server 10.0.0.11:8080;
    health_check uri=/healthz interval=5s timeout=2s fails=2 passes=2 match=good;
}
```

| Parameter | Default | Meaning |
|---|---|---|
| `uri=` | `/` | What to ask for |
| `type=` | `http` | `https`, or `tcp` to only connect. **Use `tcp` for FastCGI, uwsgi, SCGI and memcached**, and `grpc` or `grpcs` for [gRPC](http2.md#grpc): it calls the standard `grpc.health.v1.Health` service |
| `grpc_service=` | (empty) | The service to ask about with `type=grpc`. Empty means the server as a whole |
| `host=` | the name in `server` | The `Host` header, and for `https` the name in the certificate |
| `interval=` `jitter=` | 5s, a tenth of it | Time between checks, and a random time added to it |
| `timeout=` | 5s | For the whole check |
| `fails=` `passes=` | 1, 1 | Checks in a row that change the state |
| `port=` | that of `server` | Another port |
| `match=` | status 200 to 399 | A `match` block with `status`, `header` and `body`. The first 64 KB of the body are read |
| `mandatory` | | A server gets no requests before its first good check |

`https` uses the `proxy_ssl_*` lines of the `http` block. After a reload the checks start again, and until the first result every server counts as healthy, unless `mandatory` is set. If all servers fail their checks, clients get 502.

## When a server fails

**Another try.** If a server cannot be reached or breaks off, the request goes to the next one, as `proxy_next_upstream` says. A request that a server may have worked on is sent again only if its method allows that (GET, HEAD, PUT, DELETE, OPTIONS, TRACE). After the response has begun, nothing is sent again.

**Retry budget.** When many requests fail, trying each of them again would double the load of the servers that are left. So in any ten seconds at most `20%` of the requests, and 100 in any case, are sent again. `retry_budget 10% min=50;` changes that, and `retry_budget off;` removes it. Requests that never reached a server do not count.

**Circuit breaker.** `max_fails` sees only servers that do not answer. `circuit_breaker` also counts answers with status 500, 502, 503 and 504:

| Parameter | Default | Meaning |
|---|---|---|
| `errors=` | 50% | The share of errors that is too much |
| `requests=` `window=` | 20, 10s | Fewer requests than this in this time say nothing |
| `time=` | 30s | How long the server gets no requests. Then one request at a time tries it. If that fails, the time doubles, up to eight times |
| `max_ejected=` | 50% | The largest share of servers that may be missing. A group with one server is never cut off, unless this is 100% |

**When this machine runs out of ports.** Every new connection to a server needs a local port, and the system keeps it back for a while afterwards: Windows for two minutes, Linux for one. Windows has 16,384 of them and Linux about 28,000 for each server. With a small `keepalive` and many requests at the same time they can run out. The error log then says `this machine has no free port for another connection to it`, and clients get 503. The server behind the proxy is not to blame and stays in use. Set `keepalive` to about the number of requests that are answered at the same time. More about this for Windows is in [ports and waiting times](windows-ports.md).

## Watching it

- The error log says when a server is left out (`E4001`), is used again (`E4003`), or the retry budget is used up (`E4004`).
- `metrics` has for each server `upstream_available`, `upstream_healthy`, `upstream_circuit_open`, `upstream_active_requests`, `upstream_requests_total` and `upstream_failures_total`, and for each group `upstream_retries_total` and `upstream_retries_refused_total`, all with `netwebserver_` in front.
- `$upstream_addr` and `$upstream_status` show every try of a request.

## Differences from nginx

- `health_check` stands in `upstream` and not in `location`.
- `circuit_breaker` and `retry_budget` do not exist in nginx.
- Two balancing methods in one block are an error, not a warning.
- With `consistent`, all weights together may be at most 10,000.
- Not supported: `sticky route`, `sticky learn`, `least_time ... inflight`, `state`, `ntlm`. `zone` is accepted and has no effect, because there is one process.
- What is known about servers starts new with each reload.
- A shortage of local ports or open files does not count as a failure of the server. nginx leaves the server out for `fail_timeout`.
