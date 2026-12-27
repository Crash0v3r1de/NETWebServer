# NETWebServer

A web server, reverse proxy, load balancer, API gateway and cache for Windows and Linux, written in C# on .NET 10. It reads configuration files with the syntax of nginx.

```nginx
http {
    upstream app {
        server 10.0.0.11:8080;
        server 10.0.0.12:8080;
        health_check uri=/healthz;
    }

    server {
        listen 443 ssl;
        http2 on;
        server_name www.example.com;
        ssl_certificate     certs/www.pem;
        ssl_certificate_key certs/www.key;

        location /       { root /srv/www; }
        location /api/   { proxy_pass http://app; }
    }
}
```

> **Version 0.1, not ready for important sites.** It has many tests, but no independent security review and no long use in the real world yet. Names and defaults can still change.

## What it does

| | |
|---|---|
| **Web server** | Static files, HTTP/1.1, HTTP/2 and HTTP/3, TLS 1.2 and 1.3, gzip and brotli, redirects and rewriting |
| **[Reverse proxy](docs/examples.md#an-application-behind-the-proxy)** | HTTP, WebSocket, gRPC, FastCGI, uwsgi, SCGI, memcached, and [TCP](docs/tcp-proxy.md) |
| **[Load balancer](docs/load-balancing.md)** | Eight methods, health checks, circuit breaker, sticky sessions |
| **[API gateway](docs/api-gateway.md)** | API keys, signed tokens, passwords, limits and quotas, CORS |
| **[Cache](docs/caching.md)** | On disk and in memory, purging by address, prefix or tag |
| **[PHP](docs/php.md)** | Each site in processes and with an account of its own, on Windows too |
| **[Operation](docs/monitoring.md)** | Reload without interruption, metrics for Prometheus, rotation of logs, audit log |

## What matters here, in this order

1. **Security.** Never runs as an administrator, one strict reading of HTTP, safe defaults, no code from others in the program except .NET and the encryption of the system. [More](docs/security.md)
2. **Little memory and processor time.** One process with a fixed budget for memory.
3. **Logs that can be trusted.** They never slow requests down unless you want that, lost entries are counted, and nobody can forge one. [More](docs/logging.md)

Speed comes after these. nginx on Linux is faster: with small files it needs about two thirds of the processor time per request. For Windows and larger files see the [measurements](docs/benchmarks/static-files.md).

## Systems

| | |
|---|---|
| Windows | 10 (version 1809), Server 2019 and later, x64 and x86. TLS 1.3 and HTTP/3 need Windows 11 or Server 2022 (or later) |
| Linux | x64 and arm64 with OpenSSL 3. Tested on Ubuntu, Debian and Fedora |

## Try it

You need the .NET SDK 10 and a C++ compiler; [getting started](docs/getting-started.md) has the commands.

```bash
git clone https://github.com/Crash0v3r1de/NETWebServer.git
cd NETWebServer
tools/build/publish.sh                    # Windows: .\tools\build\publish.ps1
sudo tools/linux/install.sh --start       # Windows, as administrator: .\tools\windows\install.ps1 -Start
curl http://localhost/
```

## Documentation

- [Getting started](docs/getting-started.md) and [examples](docs/examples.md)
- [Migrating from nginx](docs/migrating-from-nginx.md)
- [Directives](docs/directives.md), [variables](docs/variables.md), [command line](docs/command-line.md)
- [All pages](docs/README.md)

## Taking part

[CONTRIBUTING.md](CONTRIBUTING.md) explains how to build, test and change it. Please report security holes in private, as [SECURITY.md](SECURITY.md) says.

## Licence

[Apache License 2.0](LICENSE). You may use, change, share and sell NETWebServer, also as part of your own product. If you pass it on, changed or not:

- include the [LICENSE](LICENSE),
- keep the copyright notices and the text of [NOTICE](NOTICE), which names this project,
- say in the files you changed that you changed them.

There is no warranty. The licence gives no right to use the name of the project as your own. Software by others in the finished programs is in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).

Copyright 2026 Crash0v3r1de and the NETWebServer contributors.
