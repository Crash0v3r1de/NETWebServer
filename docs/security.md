# Security

What the server does by itself, what you must do, and what it does not do. How to report a security hole is in [SECURITY.md](../SECURITY.md).

> This is version 0.1. Its own tests, fuzzing and scans are described in [security tests](security-tests.md), but **nobody independent has reviewed it yet**. Keep that in mind before you put it in front of something important.

## Without any settings

| | |
|---|---|
| **Account** | The service never runs as root, SYSTEM or an administrator. On Linux its only privilege is opening low ports, and systemd makes the rest of the system read-only for it |
| **Requests** | One strict reading of HTTP. Anything ambiguous is refused, so that this server and one behind it never understand a request differently |
| **Files** | Nothing outside `root`, also not through links. No files that begin with a dot. No device names or alternate streams on Windows |
| **TLS** | 1.2 and 1.3 only. Keys that everybody can read are refused. Certificates of servers behind the proxy are checked |
| **Headers** | What a client claims in `X-Forwarded-*` is removed |
| **PHP** | Only existing scripts inside the site run |
| **Logs** | Control characters are escaped. The headers with passwords, keys for `Authorization` and cookies never appear with their values |
| **Commands** | Only over a local socket, only for the account of the server and administrators, and all of them are in the audit log |
| **Processes** | The web server cannot start other programs. A test checks that the code for it is not even part of it |

## Limits against overload

| Limit | Default | Directive |
|---|---|---|
| Memory of buffers, zones and caches | half of the memory | `memory_budget` |
| Connections | 10,000 | `worker_connections` |
| Connections of one address | 256 | `connections_per_client` |
| Head of a request | 32 KB, 100 lines, 15 seconds | `large_client_header_buffers`, `max_headers`, `client_header_timeout` |
| Body | 1 MB, 30 seconds without data | `client_max_body_size`, `client_body_timeout` |
| Client that reads nothing | 30 seconds | `send_timeout` |
| Requests at the same time on HTTP/2 and HTTP/3 | 128 | `http2_max_concurrent_streams` |
| Regular expression | 100 ms | |

[HTTP/2](http2.md#protection-against-attacks) and [HTTP/3](http3.md#what-protects-the-server) have more of their own. Limits for single pages are up to you, see the [example](examples.md#limits-against-abuse).

No server can stop a flood that fills its line to the internet. That needs a provider.

## Before it goes on the internet

- [ ] Only the ports that are needed are open in the firewall.
- [ ] HTTP leads to HTTPS, and `Strict-Transport-Security` is set once everything works.
- [ ] A `default_server` refuses unknown names, see [which server is used](configuration.md#which-server-is-used).
- [ ] `Content-Security-Policy`, `X-Content-Type-Options` and `X-Frame-Options` suit the site. The server does not set them, because wrong ones break pages.
- [ ] Applications behind the proxy listen only on `127.0.0.1` or an internal network.
- [ ] Sign-in pages have a `limit_req` of their own.
- [ ] `client_max_body_size` is as small as possible.
- [ ] Folders with uploads run no scripts (`php_deny`), and send `X-Content-Type-Options: nosniff`.
- [ ] A cache never stores pages of users who are signed in, see the [example](examples.md#a-cache-in-front-of-a-slow-application).
- [ ] `metrics` cannot be reached from outside.
- [ ] `set_real_ip_from` names only your own load balancers.
- [ ] Somebody notices `E2031` (certificate ends), `E3003` (wrong passwords) and `E1100` (lost log entries), see [monitoring](monitoring.md).
- [ ] The permissions are as they should be: `sudo tools/linux/test-permissions.sh`, or `tools\windows\Test-NETWebServerPermissions.ps1`.
- [ ] `netwebserver -t` shows no warnings that you do not understand.

## Mistakes that open a hole

| Do not | Because |
|---|---|
| `proxy_pass http://$arg_server;` or anything else from the client | Everybody can reach your internal servers |
| `return 200 "secret";` in a protected location | `return` runs before the check, as in nginx |
| `add_header` in a location, and rely on the headers of the server | One line replaces them all. Use `add_header_inherit merge;` |
| `if ($http_x_secret = "...")` as protection | It is in every log and proxy on the way. Use [API keys](api-gateway.md#api-keys) |
| `proxy_ssl_verify off;` | Anybody on the way can read and change everything |
| `serve_dotfiles on;` | `.git` and `.env` are what scanners look for first |

## What it does not do

- **No web application firewall.** Mistakes in the application stay open.
- **No ACME client.** Use certbot or a similar program, see [certificates](certificates.md#lets-encrypt-with-certbot).
- **No revocation:** no OCSP stapling, and no lists of revoked client certificates.
- **Sites on one server share the process.** Do not host customers on it who must be protected from each other's configuration.
- **Limits are for one machine.** Two servers count separately.
