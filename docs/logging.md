# Logs

```nginx
error_log  logs/error.log warn;
error_log  syslog:server=192.0.2.10,tag=web error;      # may be repeated
audit_log  logs/audit.log;
log_rotate size=100m daily keep=14 gzip;

http {
    log_format main '$remote_addr $remote_user [$time_iso8601] "$request" $status $body_bytes_sent $request_time';
    access_log logs/access.log main;
    access_log syslog:server=192.0.2.10:514,facility=local0,tag=web main;
}
```

| Log | Contents | When its buffers are full |
|---|---|---|
| `error_log` | Problems and what the server does, each with a stable number such as `E3002` | Entries are left out and counted |
| `access_log` | One line for each request, and in a [`stream`](tcp-proxy.md) block one for each session | The same, or `overflow=wait`: requests wait |
| `audit_log` | Starts, reloads and commands, chained with hashes | It is written before the command is answered |

- Requests never wait for the disk or the network, unless `overflow=wait` is chosen. Each log has fixed buffers in memory. While the disk is busy, for example because of a virus scan, a log may use up to 8 MB more. This stops when the memory of the server is short.
- Lost entries are counted, and the error log reports the number (`E1100`).
- Control characters are escaped everywhere, so nobody can forge an entry. `escape=none` does not exist here.
- `log_rotate` works for all log files. Without it, use another tool and then `netwebserver -s reopen`.
- `error_log stderr;` writes to standard error.

## Syslog

`syslog:` works for `access_log` and `error_log`, with the parameters of nginx:

| Parameter | Default | Meaning |
|---|---|---|
| `server=ADDRESS[:PORT]` | port 514 | IP address or name, over UDP. A name is looked up at the start and at a reload |
| `server=unix:/dev/log` | | The local service, on Linux |
| `facility=NAME` | `local7` | |
| `severity=LEVEL` | `info` | For access logs. Entries of the error log keep their own level |
| `tag=NAME` | `netwebserver` | |
| `nohostname` | | Leaves out the name of this machine |

- Messages have the form of RFC 3164, one for each entry, and are cut at 8 KB.
- **UDP has no confirmation and no encryption.** A message can get lost without anybody noticing, and others on the network can read or forge it. Do not make syslog the only place for logs that you must be able to trust: keep the file as well, or send to a local service that forwards over TLS.
- If the server refuses messages, they stay in the buffers, up to about 8 MB, and are sent later. When the buffers are full, further ones are lost and counted.
