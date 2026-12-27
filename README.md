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
| Linux | x64 and arm64 with OpenSSL 3. Tested on Ubuntu, Debian, Fedora and AlmaLinux |

## Getting Started

### 1. Download

Get the file for your system from the [releases page](https://github.com/Crash0v3r1de/NETWebServer/releases). .NET is not needed.

| System | File |
|---|---|
| Windows 10 (version 1809) or later, Server 2019 or later | `netwebserver-0.1.0-win-x64-setup.exe` |
| 32-bit Windows 10 | `netwebserver-0.1.0-win-x86-setup.exe` |
| Ubuntu 22.04, Debian 12 or later | `netwebserver_0.1.0_amd64.deb` |
| The same on arm64, such as a Raspberry Pi with a 64-bit system | `netwebserver_0.1.0_arm64.deb` |
| Fedora, and AlmaLinux, Rocky Linux or Red Hat 9 or later | `netwebserver-0.1.0-1.x86_64.rpm` |
| The same on arm64 | `netwebserver-0.1.0-1.aarch64.rpm` |
| Other Linux with systemd, OpenSSL 3 and glibc 2.34 or later | `netwebserver-0.1.0-linux-x64.zip` or `-linux-arm64.zip` |
| Windows without an installer | `netwebserver-0.1.0-win-x64.zip` or `-win-x86.zip` |

There is no version for 32-bit Linux. The files are not signed, so compare them with `SHA256SUMS` from the same page:

```bash
sha256sum --check --ignore-missing SHA256SUMS
```

```powershell
Get-FileHash .\netwebserver-0.1.0-win-x64-setup.exe
```

### 2. Install

Port 80 must be free. Run the commands in the folder with the download.

**Windows, installer:** start it and follow the steps. Windows may warn about an unknown publisher. Choose the firewall option if other computers should reach the server. Without questions, as administrator:

```powershell
Start-Process .\netwebserver-0.1.0-win-x64-setup.exe '/S /FIREWALL=1' -Wait
```

**Windows, zip:** in PowerShell as administrator:

```powershell
Expand-Archive .\netwebserver-0.1.0-win-x64.zip .
cd .\netwebserver-0.1.0-win-x64
powershell -ExecutionPolicy Bypass -Command ".\install.ps1 -Start -FirewallPorts 80,443"
```

**Ubuntu and Debian:**

```bash
sudo apt install ./netwebserver_0.1.0_amd64.deb
sudo systemctl enable --now netwebserver
```

**Fedora, AlmaLinux, Rocky Linux and Red Hat** (with `yum` it is the same):

```bash
sudo dnf install ./netwebserver-0.1.0-1.x86_64.rpm
sudo systemctl enable --now netwebserver
sudo firewall-cmd --permanent --add-service=http --add-service=https
sudo firewall-cmd --reload
```

**Other Linux:**

```bash
unzip netwebserver-0.1.0-linux-x64.zip
cd netwebserver-0.1.0-linux-x64
sudo ./install.sh --start
```

Now `http://localhost/` shows an example page. To update, install the newer file the same way; your configuration stays.

| | Linux | Windows |
|---|---|---|
| Configuration | `/etc/netwebserver/netwebserver.conf` | `C:\ProgramData\NETWebServer\conf\netwebserver.conf` |
| Web pages | `/var/www/netwebserver` | `C:\ProgramData\NETWebServer\html` |
| Logs | `/var/log/netwebserver` | `C:\ProgramData\NETWebServer\logs` |

### 3. A site with HTTP

In the configuration, replace the `server` block inside `http { }`:

```nginx
server {
    listen 80;
    server_name www.example.com;
    root /var/www/netwebserver;          # Windows: C:/ProgramData/NETWebServer/html
    index index.html;

    location / { try_files $uri $uri/ =404; }
}
```

To pass requests on to an application instead:

```nginx
server {
    listen 80;
    server_name app.example.com;

    location / { proxy_pass http://127.0.0.1:5000; }
}
```

Then [apply it](#5-apply-changes).

### 4. A site with HTTPS

You need a certificate and its key as PEM files. `www.pem` has your certificate first, then the chain of the CA. Only to try it, you can make one that browsers warn about:

```bash
openssl req -x509 -newkey rsa:2048 -noenc -days 30 -subj "/CN=www.example.com" \
    -addext "subjectAltName=DNS:www.example.com" -keyout www.key -out www.pem
```

Put both where only the server and administrators can read them. A key that every account can read is refused.

```bash
sudo install -d -o root -g netwebserver -m 0750 /etc/netwebserver/certs
sudo install -o root -g netwebserver -m 0640 www.pem www.key /etc/netwebserver/certs/
```

```powershell
# As administrator
$certs = 'C:\ProgramData\NETWebServer\conf\certs'
New-Item -ItemType Directory -Force $certs | Out-Null
Copy-Item www.pem, www.key $certs
icacls $certs /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' 'NT SERVICE\NETWebServer:(OI)(CI)RX'
icacls "$certs\*" /reset
```

In the configuration, replace the `server` block with these two. The first sends visitors from HTTP to HTTPS:

```nginx
server {
    listen 80;
    server_name www.example.com;
    return 301 https://$host$request_uri;
}

server {
    listen 443 ssl;
    http2 on;
    server_name www.example.com;
    ssl_certificate     certs/www.pem;
    ssl_certificate_key certs/www.key;

    root /var/www/netwebserver;          # Windows: C:/ProgramData/NETWebServer/html
    index index.html;
}
```

[Certificates](docs/certificates.md) has more, also for Let's Encrypt. [HTTP/3](docs/http3.md) needs one more line, and a library on Linux.

### 5. Apply changes

```bash
sudo systemctl reload netwebserver
```

```powershell
# As administrator
& 'C:\Program Files\NETWebServer\netwebserver.exe' -s reload -p C:\ProgramData\NETWebServer
```

If there is a mistake, the old configuration stays in use. Windows shows the reason at once; on Linux `journalctl -u netwebserver` has it.

### Build it yourself

You need the .NET SDK 10 and a C++ compiler. The [longer guide](docs/getting-started.md) has the commands, and help if something does not work.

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
