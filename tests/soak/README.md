# The long test

Mixed traffic for three days, while the configuration is reloaded every ten minutes. It finds what short tests cannot: memory that grows slowly, files and connections that are never closed, and errors that happen once in a million requests.

| File | Purpose |
|---|---|
| `soak.py` | Everything in one program: the site, the server behind the proxy, the clients, the measuring and the report |
| `soak.conf` | The configuration of the server |

## What the clients do

- **Normal clients** ask for files of many sizes, parts of files, compressed text, proxied, chunked and cached answers, uploads, listings and PHP, over HTTP and HTTPS. **The content of every answer is checked.**
- **WebSocket clients** send messages and compare what comes back.
- **curl** does the same as the normal clients over HTTP/2 and HTTP/3.
- **300 idle connections** are used about once in 40 seconds.
- **Rude clients** stop in the middle of a request, reset the connection during a download, send noise, broken frames or too long headers, and read slowly.
- **Once an hour, a minute of full speed** with `h2load`.

`errors.log` has every wrong or missing answer. The only thing that is not an error is a connection that the server closes between two requests; the client then sends the request again (`reopened`). `h2load` cannot do that when a reload ends an HTTP/2 connection, so those requests are counted as `burst_turned_away`; nginx shows the same.

Two kinds of errors come from Windows and not from the server, because all clients share one address: new connections that get no answer, and 503 during the minute of full speed through the proxy. [Ports and waiting times](../../docs/windows-ports.md) explains both.

An HTTP/3 connection that breaks with `quic protocol error` comes from curl and lost packets. [HTTP/3](../../docs/http3.md#connections-that-break-when-packets-are-lost) explains it.

## Running it

Run it only on machines for tests. The clients need Python 3.11, `h2load`, and a `curl` with HTTP/3 for `--curl 2,3`.

1. **On the client:** `python3 soak.py backend 0.0.0.0 18190`
2. **On the server:** install NETWebServer as a service, write the site with `python3 soak.py site DIR`, and replace the words in capitals in `soak.conf`. A line at `# CONTROL` sets `control_socket` on Linux. For PHP, set up a pool, add a location at `# PHP`, and `php_mode` and `include` before `events`.
3. **On the server,** as root or administrator. With `--other` it changes between two configurations, for example one with another `server` at `# EXTRA`:

   ```
   python3 soak.py watch --program FILE --prefix DIR --config FILE --other FILE --errors error.log --out DIR
   ```
4. **On the client:** `python3 soak.py load ADDRESS --name server.test --ca ca.pem --curl 2,3 --php --out DIR`
5. **At any time:** `python3 soak.py report watch.csv load.csv`

## When it is passed

- The process is the same from the start to the end, and the error log has no `crit`, `alert` or `emerg`.
- No wrong or missing answers.
- After the first six hours, memory, handles and threads do not grow. With HTTP/3 on Linux, memory grows for longer; [HTTP/3](../../docs/http3.md#memory-on-linux) says how far.
