# Documentation

## Start here

| | |
|---|---|
| [Getting started](getting-started.md) | Build, try, install, first site, HTTPS |
| [Examples](examples.md) | Complete configurations for common tasks |
| [Migrating from nginx](migrating-from-nginx.md) | What to change, what is different, what is missing |
| [Security](security.md) | What is safe by itself, and a checklist |

## Reference

| | |
|---|---|
| [Configuration](configuration.md) | Syntax, paths, which server and location is used |
| [Directives](directives.md) | All of them, with defaults |
| [Variables](variables.md) | All of them |
| [Command line](command-line.md) | Options, commands for the running server, updates |
| [Messages](messages.md) | The numbers in the error log, and what to do |

## Guides

| | |
|---|---|
| [Certificates and keys](certificates.md) | PEM files, chains, permissions, Let's Encrypt |
| [HTTP/2](http2.md), [HTTP/3](http3.md) | Also gRPC |
| [Load balancing](load-balancing.md) | Methods, health checks, failures |
| [Caching](caching.md) | What is stored, purging |
| [API gateway](api-gateway.md) | Passwords, API keys, tokens, quotas, CORS, copies of requests |
| [PHP](php.md) | Pools with an account for each site. [Troubleshooting](troubleshooting-php.md) |
| [PHP-FPM, Python and memcached](application-backends.md) | Applications that something else runs |
| [TCP proxy](tcp-proxy.md) | Databases, TLS by name |

## Operation

| | |
|---|---|
| [Logs](logging.md) | Formats, rotation, syslog, audit log |
| [Monitoring](monitoring.md) | Metrics, alerts |
| [Permissions](permissions.md) | Who may do what, and by hand |
| [Ports and waiting times on Windows](windows-ports.md) | When a proxy runs out of ports |
| [Installation scripts and packages](../tools/README.md) | |

## How it was made

| | |
|---|---|
| [Architecture](architecture.md) | Layers, the way of a request, rules |
| [Version 0.1.0](releases/v0.1.0.md) | What works in the first release |
| [Contributing](../CONTRIBUTING.md) | Build, test, add something |
| [Licence](../LICENSE) | Apache License 2.0. [NOTICE](../NOTICE) must be passed on with it |
| [Security tests](security-tests.md) | What scans and random traffic found |
| [Benchmarks](benchmarks/README.md) | Next to nginx: [files](benchmarks/static-files.md), [TLS and QUIC](benchmarks/encrypted-connections.md), [gRPC](benchmarks/grpc.md), [arm64](benchmarks/arm64.md) |
| [Spikes](spikes/01-aot-linux.md) | Short experiments that decided something |
