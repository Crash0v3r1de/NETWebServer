# What floods of HTTP/2 frames cost

Measured on 2026-12-25 with [`bench/http2/floods.py`](../../bench/http2/floods.py) on a virtual machine with 4 processors and Debian 13. The attacker ran on the same machine: 20 connections without a pause for 10 seconds for each attack, and a new connection as soon as the server closed one. `limit_conn` and `limit_req` were not in use.

The program is the native one, with the default settings.

| Flood | Connections made | Sent, MB | CPU of the server, s per s | Highest memory, MB | Another client, median ms | slowest ms | failed |
|---|---|---|---|---|---|---|---|
| none | 0 | 0.0 | 0.01 | 34 | 0.6 | 6 | 0 |
| Rapid Reset | 3516 | 82.2 | 0.56 | 38 | 10.5 | 27 | 0 |
| MadeYouReset, window of 0 | 16909 | 53.9 | 1.47 | 48 | 6.8 | 18 | 0 |
| MadeYouReset, window too large | 16758 | 53.8 | 1.41 | 49 | 6.9 | 14 | 0 |
| CONTINUATION | 6203 | 165.0 | 0.61 | 47 | 4.1 | 10 | 0 |
| SETTINGS | 36502 | 120.1 | 1.29 | 48 | 4.7 | 11 | 0 |
| PING | 15058 | 278.5 | 1.16 | 48 | 4.5 | 9 | 0 |
| empty DATA | 3827 | 128.9 | 0.58 | 48 | 6.1 | 21 | 0 |
| PRIORITY | 8355 | 329.7 | 0.76 | 48 | 3.8 | 10 | 0 |
| answers never read | 120 | 119.0 | 0.81 | 49 | 34.7 | 73 | 0 |

- **Memory** never went above 49 MB; at rest it was 34 MB.
- **Nobody else was refused.** Every request of the well-behaved client was answered. Part of its wait comes from the attacker, which used the same processors.
- **An attacker needs a new connection every time.** `limit_conn` and a firewall work against that as with HTTP/1.1.

A first version ran a request even if its stream had ended already, and threw it away afterwards. Rapid Reset cost 2.8 processors then, with less than half of the connections. Now such a request is only logged.

## Conformance

`h2spec` 2.6.0 with `--strict`: 147 of 147 tests passed over TLS. Without TLS it was 146: the test for an invalid start of the connection expects HTTP/2, but the port also speaks HTTP/1.1, so it answers with an error of HTTP/1.1 and closes the connection.
