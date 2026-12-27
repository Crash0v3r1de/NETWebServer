# Tools

| Folder | What it holds |
|---|---|
| `build/` | Build, test, publish, fuzz and compare |
| `linux/` | Install and remove the systemd service, and PHP pools |
| `windows/` | Install and remove the Windows service, and PHP pools |

## Run as a service

Publish first: `tools/build/publish.sh`, or `tools\build\publish.ps1` on Windows. Both installers can show what they do without doing it. They never change an existing configuration, and running one again updates the program.

| | Linux | Windows (as administrator) |
|---|---|---|
| Show only | `tools/linux/install.sh --dry-run` | `tools\windows\install.ps1 -WhatIf` |
| Install and start | `sudo tools/linux/install.sh --start` | `tools\windows\install.ps1 -Start` |
| Open ports in the firewall | not done | add `-FirewallPorts 80,443`, and `-FirewallUdpPorts 443` for HTTP/3 |
| Reload | `systemctl reload netwebserver` | `netwebserver -s reload -p C:\ProgramData\NETWebServer` |
| Remove | `sudo tools/linux/uninstall.sh` | `tools\windows\uninstall.ps1` |
| Remove with configuration and logs | add `--remove-data` | add `-RemoveData` |

## Packages

| | Make it | Install |
|---|---|---|
| Debian, Ubuntu | `tools/build/package.sh deb` | `apt install ./netwebserver_0.1.0_amd64.deb` |
| Fedora and relatives | `tools/build/package.sh rpm` (needs `rpm-build`) | `dnf install ./netwebserver-0.1.0-1.x86_64.rpm` |
| Linux without these | `tools/build/package.sh zip` (needs `zip`) | Unpack it, then `sudo ./install.sh --start` |
| Windows, installer | `tools\build\package.ps1 -Installer` (needs [NSIS](https://nsis.sourceforge.io)) | Start `netwebserver-0.1.0-win-x64-setup.exe` |
| Windows, zip | `tools\build\package.ps1` | Unpack it, then `install.ps1 -Start` as administrator |

They contain what `publish` made with the licence and notices, and go to `artifacts/packages`. They are not signed.

[A workflow on GitHub](../CONTRIBUTING.md#a-release) makes all of them for a new version.

- **32-bit Windows:** `-Runtime win-x86` for `publish.ps1` and `package.ps1`. A 32-bit program can use only 2 to 4 GB of memory, so choose x64 where possible. .NET does not exist for 32-bit Linux.
- **The Windows installer** runs `install.ps1`, so the result is the same. Without windows, as administrator: `setup.exe /S`, with `/START=0` to not start the service, and `/FIREWALL=1` and `/HTTP3=1` to open ports. To remove it: `uninstall.exe /S`, with `/REMOVEDATA=1` to delete configuration and logs too.
- **Same accounts and permissions as below.** Only with `.deb` and `.rpm` the program is elsewhere: in `/usr/libexec/netwebserver`, with a link in `/usr/bin`. The scripts for PHP pools are in `/usr/libexec/netwebserver/tools`.
- **The Linux packages do not start the service:** `systemctl enable --now netwebserver`.
- **An update restarts the server if it runs,** after checking that the new version accepts the configuration. If not, the old one keeps running. Your changes to the configuration are kept.
- **Removing** keeps configuration, logs and web pages. `apt purge` deletes the first two and the account. PHP pools must be removed first.
- **HTTP/3 on Linux** needs `libmsquic`, which the packages recommend but do not require. It comes from Microsoft's package source, which `docs/http3.md` explains.
- **Build on the oldest Linux that you support.** The programs do not run with an older C library than the one they were built with.
- A server from `install.sh` must be removed with `uninstall.sh` before a package is installed. The configuration stays.

## PHP pools

Each pool is a service with its own account that runs PHP for one site. `docs/php.md` explains them.

| | Linux | Windows (as administrator) |
|---|---|---|
| Set up, change or update | `sudo tools/linux/new-php-pool.sh --name app --site-root /srv/app --writable uploads` | `tools\windows\New-PhpPool.ps1 -Name app -SiteRoot D:\sites\app -Writable uploads` |
| Show only | add `--dry-run` | add `-WhatIf` |
| Check all permissions | `sudo tools/linux/test-permissions.sh` | `tools\windows\Test-NETWebServerPermissions.ps1` |
| Remove | `sudo tools/linux/remove-php-pool.sh --name app` | `tools\windows\Remove-PhpPool.ps1 -Name app` |
| Remove with sessions and log | add `--remove-data` | add `-RemoveData` |

- **Running the setup again** changes the settings. The first permissions of the site are remembered, and removal restores them.
- **A failure is undone.** This includes the case that the pool can read something of the web server when it starts.
- Pools must be removed before the web server is.

The scripts were tested on Windows 10, Windows Server 2019 and Ubuntu 26.04 with `tests/php-pools`, which sets up two pools and attacks everything else from one of them. Use that only on a computer for tests.

## Accounts and permissions

The server never runs as root, SYSTEM or an administrator.

| | Linux | Windows |
|---|---|---|
| Account | `netwebserver`: no password, no shell | `NT SERVICE\NETWebServer`: managed by Windows, no password, cannot sign in |
| Program | `/usr/local/lib/netwebserver` | `C:\Program Files\NETWebServer` |
| Configuration and keys, read only | `/etc/netwebserver` | `C:\ProgramData\NETWebServer\conf` |
| Logs | `/var/log/netwebserver` | `C:\ProgramData\NETWebServer\logs` |
| Control socket | `/run/netwebserver` | `C:\ProgramData\NETWebServer\run` |
| Web pages, read only | `/var/www/netwebserver` | `C:\ProgramData\NETWebServer\html` |

`docs/permissions.md` has the complete table, with PHP, and the commands for doing it by hand.

- **Only administrators can change the configuration**, because it decides which files the server hands out. Other users of the computer can read neither the keys nor the logs.
- **Web pages elsewhere** must be readable for the account. On Windows: `icacls C:\sites /grant "NT SERVICE\NETWebServer:(OI)(CI)RX"`.
- **Linux:** the unit also makes the rest of the system read-only for the server and allows only the system calls it needs. The one privilege left is opening ports below 1024.
- **Windows:** the installer refuses a data directory that somebody else has created, because its owner could change the permissions later.
- **If the service does not start on Windows,** the reason is in the event log under Applications, source `NETWebServer`.
