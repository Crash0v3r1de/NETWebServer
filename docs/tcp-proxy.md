# TCP proxy

A `stream` block passes TCP connections on to other servers: databases, mail, SSH, or TLS that must stay encrypted. It stands beside `http`, not inside it. The directives are those of nginx.

```nginx
stream {
    upstream database {
        least_conn;
        server 192.0.2.11:5432 max_fails=2 fail_timeout=30s;
        server 192.0.2.12:5432;
        server 192.0.2.13:5432 backup;
        health_check interval=5s;
    }

    server {
        listen 5432;
        proxy_pass database;
        proxy_connect_timeout 3s;
        proxy_timeout 1h;

        allow 10.0.0.0/8;
        deny all;
    }
}
```

**A server that this proxy can reach is now reachable for everyone who can reach the proxy.** Restrict it with `allow` and `deny`.

## Choosing the server by TLS name, without decrypting

```nginx
stream {
    map $ssl_preread_server_name $backend {
        hostnames;
        shop.example.com    192.0.2.21:443;
        *.apps.example.com  apps;
        default             192.0.2.20:443;
    }

    upstream apps { server 192.0.2.31:443; server 192.0.2.32:443; }

    server {
        listen 443;
        ssl_preread on;
        proxy_pass $backend;
    }
}
```

- The proxy reads the first message of the handshake and passes it on unchanged. It has no keys and sees no data.
- The client chooses the name. Always use a `map` with the names that you allow: with `proxy_pass $ssl_preread_server_name:443` clients could reach any server in your network, and the configuration check warns about it.
- A client that does not speak TLS gets empty variables. `$ssl_preread_protocol` in a `map` can send it to SSH, for example.
- A broken first message, or one with more than one name, ends the connection.
- With Encrypted Client Hello the visible name is only that of the client's TLS provider.

## Ending TLS here, or adding it

```nginx
stream {
    server {
        listen 6380 ssl;
        ssl_certificate      /etc/netwebserver/cert.pem;
        ssl_certificate_key  /etc/netwebserver/cert.key;
        ssl_verify_client    on;                              # only clients with a certificate
        ssl_client_certificate /etc/netwebserver/clients.pem;

        proxy_pass 127.0.0.1:6379;
    }

    server {
        listen 127.0.0.1:5432;
        proxy_pass db.example.com:5433;
        proxy_ssl on;                                         # encrypted from here to the server
        proxy_ssl_trusted_certificate /etc/netwebserver/ca.pem;
    }
}
```

The certificate of the server behind is checked unless `proxy_ssl_verify off` is set. nginx does not check it by default.

## The client's address

The server behind sees the address of the proxy. Two ways to keep the client's:

- `proxy_protocol on;` sends the PROXY protocol, version 1, before the data. The server behind must expect it.
- With `listen 5432 proxy_protocol;` and `set_real_ip_from 192.0.2.1;` the proxy accepts that header from a load balancer in front. The address in it then counts for logs, `allow`, `deny` and limits. Every other client is refused.

## Directives

Unless noted, they can be in `stream` and `server`.

| Directive | Default | |
|---|---|---|
| `listen ADDRESS:PORT [ssl] [proxy_protocol] [backlog=N]` | | In `server`; may be repeated |
| `proxy_pass ADDRESS` | | In `server`: `host:port`, `unix:/path`, the name of an `upstream`, or variables |
| `proxy_connect_timeout` | 5s | nginx: 60s |
| `proxy_timeout` | 10m | Ends a session in which nothing was sent for this time |
| `proxy_half_close` | off | `on`: one side may finish sending while the other goes on |
| `proxy_next_upstream`, `_tries`, `_timeout` | on, 0, 0 | Another server if no connection can be made |
| `proxy_protocol` | off | |
| `proxy_ssl`, `proxy_ssl_*` | off | As for HTTP |
| `ssl_*` | | As for HTTP, and `ssl_alpn NAME...` |
| `ssl_handshake_timeout` | 15s | nginx: 60s |
| `ssl_preread` | off | |
| `preread_timeout` | 30s | |
| `proxy_protocol_timeout` | 15s | nginx: 30s |
| `allow`, `deny` | | The first line that matches decides |
| `connections_per_client` | 256 | In `stream`. Connections of `http` and `stream` count together, and the larger limit applies |
| `limit_conn_zone`, `limit_conn` | | The zone in `stream` |
| `map SOURCE $NAME { ... }` | | In `stream`; exact values, `default`, and with `hostnames` also `*.example.com`. No regular expressions |
| `log_format`, `access_log` | `logs/stream.log` | nginx writes no log by default |
| `resolver`, `resolver_timeout` | the system's | |

In an `upstream`: `server`, `least_conn`, `random`, `hash KEY [consistent]`, `health_check` (`type=tcp` or `type=http`), `circuit_breaker` and `zone`. See [load balancing](load-balancing.md).

## Variables

| | |
|---|---|
| Client | `$remote_addr` `$remote_port` `$binary_remote_addr` `$realip_remote_addr` `$realip_remote_port` `$server_addr` `$server_port` `$protocol` `$connection` |
| Session | `$status` `$bytes_sent` `$bytes_received` `$session_time` |
| Server behind | `$upstream_addr` `$upstream_connect_time` `$upstream_first_byte_time` `$upstream_session_time` `$upstream_bytes_sent` `$upstream_bytes_received` |
| TLS | `$ssl_protocol` `$ssl_cipher` `$ssl_server_name` `$ssl_alpn_protocol` `$ssl_client_verify` `$ssl_client_s_dn` `$ssl_client_i_dn` `$ssl_client_serial` `$ssl_client_fingerprint` |
| Preread | `$ssl_preread_server_name` `$ssl_preread_alpn_protocols` `$ssl_preread_protocol` |
| Time and process | `$time_local` `$time_iso8601` `$msec` `$pid` `$hostname` |

`$status`: 200 the session ended, 400 the first bytes were wrong or late or the client certificate was not valid, 403 `deny`, 500 a problem in this server, 502 no server behind took the connection, 503 `limit_conn`.

## Reloads and stopping

- A session keeps its configuration and its server until it ends, also when a reload removes the address.
- `-s quit` waits for sessions as long as `worker_shutdown_timeout` allows, and then ends them.

## Not supported yet

UDP, `server_name`, regular expressions in `map`, rate limits for single sessions, and `listen` on Unix sockets.
