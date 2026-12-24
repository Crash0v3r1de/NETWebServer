# Tools

| Folder | What it holds |
|---|---|
| `build/` | Build, test, publish, fuzz and compare |
| `linux/` | Install and remove the systemd service |
| `windows/` | Install and remove the Windows service |

## Run as a service

Publish first: `tools/build/publish.sh`, or `tools\build\publish.ps1` on Windows. Both installers can show what they do without doing it. They never change an existing configuration, and running one again updates the program.

| | Linux | Windows (as administrator) |
|---|---|---|
| Show only | `tools/linux/install.sh --dry-run` | `tools\windows\install.ps1 -WhatIf` |
| Install and start | `sudo tools/linux/install.sh --start` | `tools\windows\install.ps1 -Start` |
| Open ports in the firewall | not done | add `-FirewallPorts 80,443` |
| Reload | `systemctl reload netwebserver` | `netwebserver -s reload -p C:\ProgramData\NETWebServer` |
| Remove | `sudo tools/linux/uninstall.sh` | `tools\windows\uninstall.ps1` |
| Remove with configuration and logs | add `--remove-data` | add `-RemoveData` |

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

- **Only administrators can change the configuration**, because it decides which files the server hands out. Other users of the computer can read neither the keys nor the logs.
- **Web pages elsewhere** must be readable for the account. On Windows: `icacls C:\sites /grant "NT SERVICE\NETWebServer:(OI)(CI)RX"`.
- **Linux:** the unit also makes the rest of the system read-only for the server and allows only the system calls it needs. The one privilege left is opening ports below 1024.
- **Windows:** the installer refuses a data directory that somebody else has created, because its owner could change the permissions later.
- **If the service does not start on Windows,** the reason is in the event log under Applications, source `NETWebServer`.
