# HTTP/3

HTTP/3 carries the same requests as HTTP/2, but over QUIC (UDP) instead of TCP. A lost packet delays only the request it belongs to, a connection starts with fewer round trips, and all of it is encrypted.

## Requirements

| System | What is needed |
|---|---|
| Windows 11, Windows Server 2022 and later | Nothing. `msquic.dll` comes with the program |
| Windows 10, Windows Server 2019 | Not possible: Windows has no TLS 1.3 there |
| Linux | The library `libmsquic`, version 2. Microsoft's package source has it for Debian, Ubuntu, Fedora and Red Hat: install `packages-microsoft-prod` for your system, then `libmsquic` |

A very new Fedora may have no package of its own yet. On Fedora 45 the one for Fedora 43 works.

A configuration that asks for HTTP/3 on a system without it is refused with the reason. Everything else works without the library.

UDP must be allowed through every firewall on the way, for the same port number as TCP.

On Linux, larger buffers help at high speed: `sysctl -w net.core.rmem_max=7500000 net.core.wmem_max=7500000`.

## Turning it on

```nginx
http {
    server {
        listen 443 ssl;
        listen 443 quic;
        http2 on;

        server_name www.example.com;
        ssl_certificate     certs/www.pem;
        ssl_certificate_key certs/www.key;

        root /srv/www;
    }
}
```

Keep the TCP listener. Browsers connect over TCP first, and change to HTTP/3 when a response says that it is available. The server adds that header to every response over TLS:

```
Alt-Svc: h3=":443"; ma=86400
```

If clients see another port than the server, because something in front translates it, turn that off and set the header yourself:

```nginx
http3_advertise off;
add_header Alt-Svc 'h3=":443"; ma=86400' always;
```

## Directives

| Directive | Default | Where | |
|---|---|---|---|
| `listen ADDRESS quic` | | `server` | Accepts HTTP/3 on an address. Not together with `ssl` or `proxy_protocol` in one line. `default_server` and `backlog=` work as usual; the latter limits handshakes in progress |
| `http3 on\|off` | `on` | `http`, `server` | With `off`, clients cannot connect to this server over QUIC even if its address accepts others |
| `http3_max_concurrent_streams N` | `128` | `http`, `server` | Requests in progress for each connection |
| `http3_advertise on\|off` | `on` | `http`, `server` | The `Alt-Svc` header |

`$http3` is `h3` for such a request and empty for others, and `$server_protocol` is `HTTP/3.0`. For both kinds of HTTP with streams, `$request_length` counts headers before compression.

These settings of other versions apply too: `client_header_timeout`, `client_body_timeout`, `send_timeout`, `keepalive_timeout`, `keepalive_requests`, `large_client_header_buffers`, `max_headers`, `connections_per_client` and all `ssl_*` directives. TLS 1.3 must be allowed.

## Differences from nginx

- **`Alt-Svc` is sent automatically.** nginx leaves it to `add_header`. A header of your own replaces ours.
- **No early data (0-RTT).** It can be recorded and sent again by others, so a request in it could be carried out twice.
- **`reuseport` is accepted and does nothing.** The server spreads the work by itself.
- **No `quic_retry`, `quic_gso`, `quic_host_key` or `quic_bpf`.** MsQuic asks a client to prove its address by itself when many handshakes are open, uses segmentation offload where it exists, and follows clients that change their network.
- **The UDP port is taken on every address of the machine,** also with `listen 127.0.0.1:443 quic`, because MsQuic works that way. Clients on other addresses are refused during the handshake. Use the firewall if they should get no answer at all. No other program can use the same UDP port on another address.
- **A busy connection may pass `keepalive_requests`.** Like after a reload, the server waits for a moment without new requests, for up to 10 seconds, before it ends the connection. Chrome fails a request that it starts at the very moment when it is told to use another connection; with nginx this can happen after every 1,000 requests of a busy page.
- **Do not confine the server to some of the machine's processors** (`AllowedCPUs`, `taskset`, `docker --cpuset-cpus`). MsQuic prepares itself for all of them, and under load about one new connection in 100 then takes a second longer. Limits on processor time (`CPUQuota`, `docker --cpus`) are fine.
- **Clients behind the UDP ports 1900, 5353 and 11211 get no answer,** because attackers use them for reflection. MsQuic decides that. Browsers use HTTP/2 then.
- **Priorities are read and not used,** because QUIC in .NET cannot send one stream before another.

## Connections that break when packets are lost

**What happens:** when packets are lost or overtake each other at the start of a connection, some clients end it. Requests on it fail, and the client must send them again. Without loss it did not happen in 815 connections. The 72-hour test saw it once in its first four and a half hours.

**Why:** MsQuic gives a connection new IDs right after the handshake, because its packets then arrive at another processor.

| Client | What it does |
|---|---|
| curl with OpenSSL 3.5 (Debian 13) | If the message with the new IDs has to be sent twice, OpenSSL counts them twice and reports `quic protocol error`. RFC 9000 (19.15) says that a repeated message is not an error |
| curl with ngtcp2 | A late packet still has the old ID. MsQuic answers that it does not know it, and the client reports `ERR_DRAINING` |

**How often:** with 1% of the packets lost and 5% in the wrong order, on a Raspberry Pi with four clients at once, 2 to 5 of 100 connections broke. That is far worse than a usual network.

**What to do:** nothing in the server's configuration changes it, and .NET has no setting for it. Let programs that use HTTP/3 repeat requests that failed, or use HTTP/2 for them. Browsers were not tested with lost packets. With `error_log ... info` the server says why it lost a connection.

## Memory on Linux

MsQuic keeps the buffers for its packets after a busy moment and does not give them back: for each processor up to 256 for sending and 256 for receiving, about 35 MB together. The memory of the server can therefore grow for hours or days until it reaches that limit, on a machine with 8 processors at about 270 MB more. This is not counted in `memory_budget`. .NET has no setting for it.

## What protects the server

| Attack | What happens |
|---|---|
| Handshakes with false addresses | QUIC sends at most three times what it received until the address is proven. Limits for clients are checked before the certificate is used, and a place is reserved only for a proven address |
| Requests that are opened and reset at once | A connection has 1,000 points. A request that ends early costs 10, and 100 come back each second. Without points the connection is closed. A request counts until its work has stopped |
| Frames without content, or of unknown kinds | They cost points as well |
| Headers that expand | Nothing refers to earlier headers: the server announces a table of size zero. The size after decompression is limited while it is read |
| Slow headers, slow bodies, clients that read nothing | The same time limits as for the other versions |
| Header tricks | The same rules as for HTTP/2, so that no request can mean two things to a server behind |

The access log waits until the client has confirmed the whole response, so a response that did not arrive is not logged as complete.

## Checking it

```
curl --http3-only -v https://www.example.com/
```

curl needs to be built with HTTP/3; `curl --version` lists it under "Features". In the metrics, finished and failed QUIC handshakes are counted with those of TLS. The error log at level `info` says why a client was refused.
