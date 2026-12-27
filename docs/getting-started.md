# Getting started

From nothing to a running site. If the releases page on GitHub has a package for your system, install it as [tools](../tools/README.md#packages) describes and go on with [your first site](#5-your-first-site). Otherwise build it, which takes a few minutes.

## 1. What you need

| | Windows | Linux |
|---|---|---|
| To run it | Windows 10 version 1809, Server 2019 or later, x64 or x86 | x64 or arm64, OpenSSL 3, systemd for the service |
| To build it | .NET SDK 10, and the C++ build tools of Visual Studio | .NET SDK 10, `clang`, and the headers of zlib |

```bash
sudo apt install clang zlib1g-dev        # Debian, Ubuntu
sudo dnf install clang zlib-ng-compat-devel   # Fedora
```

```powershell
winget install Microsoft.DotNet.SDK.10
winget install Microsoft.VisualStudio.BuildTools --override "--passive --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"
```

The finished program needs neither .NET nor any of these. Tested systems: Windows 10, Server 2019 and Server 2022, Ubuntu 24.04 and 26.04, Debian 13, Fedora 45. HTTP/3 has [requirements of its own](http3.md#requirements).

## 2. Build it

```bash
git clone https://github.com/Crash0v3r1de/NETWebServer.git
cd NETWebServer
tools/build/publish.sh                   # Windows: .\tools\build\publish.ps1
```

The program is now in `artifacts/linux/publish/NETWebServer.Server/release_linux-x64`, or `artifacts\windows\publish\NETWebServer.Server\release_win-x64`.

On Linux, build on the oldest system that you want to run it on. The program does not start with an older C library.

## 3. Try it without installing

Make a folder with a configuration and a page. No special rights are needed for a port above 1024.

```bash
mkdir -p ~/try/conf ~/try/html
echo '<h1>It works</h1>' > ~/try/html/index.html
```

`~/try/conf/netwebserver.conf`:

```nginx
error_log stderr notice;

http {
    server {
        listen 127.0.0.1:8080;
        root html;
    }
}
```

```bash
cd artifacts/linux/publish/NETWebServer.Server/release_linux-x64
./netwebserver -t -p ~/try        # "test is successful"
./netwebserver -p ~/try           # runs until Ctrl+C
curl http://127.0.0.1:8080/       # in another terminal
```

On Windows the same with `netwebserver.exe -p C:\try`.

On Linux it may warn that few files can be open at once. That does not matter here, and the installed service has a higher limit.

## 4. Install it as a service

```bash
sudo tools/linux/install.sh --dry-run    # shows what it would do
sudo tools/linux/install.sh --start
```

```powershell
# As administrator
.\tools\windows\install.ps1 -WhatIf      # shows what it would do
.\tools\windows\install.ps1 -Start -FirewallPorts 80,443
```

The server gets an account of its own that can read only what it needs. Packages (`.deb`, `.rpm`, zip, and an installer for Windows) can be made too, see [tools](../tools/README.md#packages).

| | Linux | Windows |
|---|---|---|
| Configuration | `/etc/netwebserver/netwebserver.conf` | `C:\ProgramData\NETWebServer\conf\netwebserver.conf` |
| Pages | `/var/www/netwebserver` | `C:\ProgramData\NETWebServer\html` |
| Logs | `/var/log/netwebserver` | `C:\ProgramData\NETWebServer\logs` |

## 5. Your first site

Replace the `server` block in the configuration:

```nginx
server {
    listen 80;
    server_name www.example.com;
    root /srv/www;                       # Windows: C:/sites/www
    index index.html;

    location / { try_files $uri $uri/ =404; }
}
```

The account of the server must be able to read the folder:

```bash
sudo chmod -R o=rX /srv/www
```

```powershell
icacls C:\sites\www /grant "NT SERVICE\NETWebServer:(OI)(CI)RX"
```

Check and apply:

```bash
sudo systemctl reload netwebserver
```

```powershell
& 'C:\Program Files\NETWebServer\netwebserver.exe' -s reload -p C:\ProgramData\NETWebServer
```

If there is a mistake, the old configuration stays in use, and the message says what is wrong and where.

## 6. HTTPS

Put the certificate and the key next to the configuration, with [permissions](certificates.md#permissions-of-the-key) that keep others out. A key that every account can read is refused.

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
    ssl_certificate     certs/www.pem;   # the certificate, then the chain
    ssl_certificate_key certs/www.key;
    root /srv/www;
}
```

## If something does not work

| What you see | Why |
|---|---|
| 403 or 404 for a page that exists | The account of the server cannot read the file or a folder above it, the file begins with a dot, or a link leads out of `root` |
| `unknown directive` | A typing mistake, or [something that nginx has and this server does not](migrating-from-nginx.md) |
| The service does not start | Linux: `journalctl -u netwebserver`. Windows: the event log, source `NETWebServer` |
| The port is in use | Linux: `ss -ltnp`. Windows: `netstat -abno`. On Windows IIS is a common reason |
| 502 | The server behind the proxy does not answer. The error log says why |
| Changes have no effect | Was it reloaded? `-s reload` answers with the result |

The [messages](messages.md) have a list of their own.

## Next

[Examples](examples.md) for common tasks, [configuration](configuration.md) for how it all works, and the [security checklist](security.md#before-it-goes-on-the-internet).
