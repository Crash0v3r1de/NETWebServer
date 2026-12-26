# Security tests of the running server

Run on 25 December 2026 against the Windows and the Linux build, with a small site that uses static files, a directory listing, a password, a proxy, a cache, rewriting, limits and a WebSocket.

## A crash found and fixed

**A client could crash the server on Linux through an encrypted connection.** In the tests it took 1,300 to 4,300 connections that opened a WebSocket, kept sending, and were ended by the server behind the proxy at the same moment.

- **Cause:** when a server ends an encrypted connection, it sends a goodbye (`close_notify`). .NET's `SslStream` protects reading and writing against each other, but not this goodbye. If data arrived at that moment, two threads worked in OpenSSL on one connection. One freed a buffer that the other still used.
- **Where:** WebSocket tunnels, the TCP proxy with TLS, and the end of each HTTP/2 connection.
- **Since when:** the two threads could always meet. It became a crash with the option that lets OpenSSL free its buffers early.
- **Fix:** `SecureTransport` lets only one thread at a time into OpenSSL. Speed and memory are the same as before.

| | Before | After |
|---|---|---|
| Test made for this (`Sending_can_end_while_data_arrives`), on Debian | crashed 5 of 5 times | passed 25 of 25 times |
| Random WebSocket traffic over TLS | crashed after 1,312 connections | 26,363 connections, no crash |
| Invalid memory accesses that valgrind reported | 47 | 0 |

## ZAP

ZAP 2.17.1, passive and active scan with the policy "Pen Test", about 17,500 requests in all: HTTP and HTTPS on Windows, HTTP on Linux.

**No injection, path traversal, source code disclosure or remote execution was reported**, and the server kept running. What was reported:

| Finding | Risk | Verdict |
|---|---|---|
| Old TLS 1.2 ciphers with an RSA certificate (Windows) | High | **Confirmed.** Windows offers them. How to turn them off is in [certificates.md](certificates.md#old-ciphers-on-windows). Linux does not offer `TLS_RSA_*` |
| Certificate not trusted, ends soon, no stapling | High | The certificate of the test site. OCSP stapling does not exist yet |
| No `Content-Security-Policy`, `X-Frame-Options`, `Strict-Transport-Security`, `X-Content-Type-Options` | Medium, low | Confirmed and intended: as in nginx, the site sets them with `add_header` |
| Directory listing, password without TLS | Medium | The test site asks for both |
| Forms without a token against forged requests | Medium | The page of the test site |
| Site only over HTTP | Medium | False: HTTPS was on another port |
| GET accepted where a form uses POST | Information | The test application behind the proxy answers both |
| Different answers to other browsers' names | Information | False: three names got the same answers for three addresses |

## WebSocket

ZAP's connector cannot test WebSockets, so a script did. Broken and random frames, lengths of 2^63 - 1, changed bytes in the request, and connections cut off at any point changed nothing for other clients. Contradictory lengths, bare line feeds and NUL bytes in the opening request were refused with 400, and a key of 60,000 bytes with 431.

## Not covered

Pages behind a login, HTTP/2 and HTTP/3 (ZAP speaks HTTP/1.1 here; they have their own tests of floods and random input), and real applications. ZAP's browser spider did not start. This is no replacement for a review by independent people.
