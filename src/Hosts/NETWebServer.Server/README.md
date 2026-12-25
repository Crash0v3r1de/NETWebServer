# NETWebServer.Server

The `netwebserver` program: command line, start and stop, reload, commands, and the list of what the server contains (`Features.cs`).

- **Input trusted:** the command line, signals, and the control socket. Configuration goes through `NETWebServer.Configuration`.
- **Must not:** contain protocol or feature code, start processes, or read settings from environment variables. The one exception is systemd's own variables, which are read in `NETWebServer.Platform`.

## Commands

`netwebserver -s reload|reopen|quit|stop` sends one word over a local socket (`control_socket`, by default `run/control.sock` under the prefix) and waits for the result. `-s purge` sends the name of a cache and what to delete from it (`docs/caching.md`). On Linux the signals `HUP`, `USR1`, `QUIT`, `TERM` and `INT` work too.

- The socket file can be used only by the server's account and administrators. On Linux the server also asks the kernel who is at the other end.
- It never listens on the network.
- One thread carries out all commands, one after another. Only a purge runs beside it, because it may read many files. Each is recorded in the audit log (`audit_log`, by default `logs/audit.log`). `netwebserver --check-audit file...` checks that log.

## Reload

A reload is all or nothing. First comes everything that can fail: reading and checking the files, certificates, log files, memory and new addresses. If any of it fails, the running configuration stays and the reasons are returned.

After that the change cannot fail:

- Each request uses the settings that were current when it started. Open connections stay open and use the new settings from their next request on.
- Addresses in both configurations stay open. Connections on a removed address, or on one that begins or stops using TLS, end after their current request.
- The counters of request limits go on if the zone's name, size and key are the same.
- The old configuration is freed when no request uses it any more.

`backlog` of an open address changes only with a restart.
