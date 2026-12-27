# Messages in the error log

Each message has a number that stays the same when its text changes. Search and alert by the number.

```text
2026/12/23 21:04:05 [error] 4711: E4000 cannot use server 10.0.0.12:8080: connection refused
```

Date, time and time zone are those of the machine. `[error]` is the level, `4711` the number of the process. How to choose the level, rotate the file and send it elsewhere is in [logs](logging.md).

A message that repeats very often is left out after a while, and `E1102` says how many were.

## The program

| Number | Meaning | What to do |
|---|---|---|
| `E1000` | The server starts. The version and the system | |
| `E1001` | It is ready | |
| `E1002` | It stops, and waits for requests in progress | |
| `E1003` | It has stopped | |
| `E1004` | A reload begins, and who asked for it | |
| `E1005` | The new configuration is in use | |
| `E1006` | The reload failed. **The old configuration is still in use** | Run `netwebserver -t` |
| `E1007` | The server could not start | The text has the reason: often a port that another program uses |
| `E1010` | A mistake in the configuration, with file, line and column | |
| `E1011` | Something in the configuration has no effect or is risky | Read it once. `netwebserver -t` shows the same |
| `E1020` | The system lacks something, such as TLS 1.3 on Windows 10 | |
| `E1099` | An error in the server itself | Please report it, with the lines that follow |

## Logs and commands

| Number | Meaning | What to do |
|---|---|---|
| `E1100` | Log entries were lost, because the disk or the network was too slow | See [logs](logging.md). `overflow=wait` prevents it for access logs |
| `E1101` | A log file cannot be written | Free space, and permissions of the folder |
| `E1102` | How many messages of one number were left out | |
| `E1103` | The log files were opened again | |
| `E1104` | A value was left out of an entry, because it belonged to another request | Always an error in the server. Please report it |
| `E1105` | The audit log could not be written | As for `E1101` |
| `E1110` | The control socket failed, or refused somebody | Use the account of the server or an administrator |

## Connections

| Number | Meaning | What to do |
|---|---|---|
| `E2000` | Listening on an address | |
| `E2002` | A connection could not be accepted | Usually too many open files. The limit is `LimitNOFILE` of the systemd unit |
| `E2003` | No longer listening on an address, after a reload | |
| `E2010` | A client was refused: `connections_per_client` or `worker_connections` is reached | One address with very many connections is an attack, or a proxy that `connections_per_client` should allow for |
| `E2011` | A client was refused because the memory budget is used up | Raise `memory_budget`, or lower the sizes of zones and caches |
| `E2020` | Not used at present | |
| `E2021` | Not used at present | |
| `E2030` | A TLS or QUIC handshake failed, with the reason | Normal for scanners. If real clients fail, compare their TLS version |
| `E2031` | A certificate has ended or ends within 14 days. Checked at the start and at each reload | Renew it, then reload |
| `E2032` | Only on Windows: a reload changed the intermediate certificates of a certificate that is already in use | Restart the server. See [certificates](certificates.md#changing-certificates) |

## Requests

| Number | Meaning | What to do |
|---|---|---|
| `E3000` | A request was refused: broken syntax, a rule, or a client certificate | Normal on the internet |
| `E3001` | A request failed because of a file or an error in the server | Permissions of the file; otherwise please report it |
| `E3002` | A limit or quota was reached | See [limits](api-gateway.md#how-much-they-may-do) |
| `E3003` | A password, key or token was wrong. Has the address of the client, never the secret | Many from one address: somebody is guessing |
| `E3004` | The keys for tokens, or the server of `auth_request`, cannot be reached | Until then nobody gets in |
| `E3005` | A copy for `mirror` was not sent | |

## Servers behind the proxy

| Number | Meaning | What to do |
|---|---|---|
| `E4000` | A server did not answer, or not properly | The text has the server and the reason |
| `E4001` | A server gets no more requests for now | |
| `E4002` | The address of a name cannot be found | Check DNS, and `resolver` |
| `E4003` | A server works again | |
| `E4004` | Requests were not sent to another server, because of `retry_budget` | Something is wrong with most servers |
| `E4010` | What an application wrote to its error output | |
| `E4011` | A script was not run | See [which scripts run](application-backends.md#which-scripts-run) |
| `E4020` | A file of a cache was damaged and was deleted | Harmless once. If it repeats, check the disk |
| `E4021` | A response could not be stored, refreshed or deleted | Free space and permissions |
| `E4022` | What a cache had at the start | |
| `E4023` | What a purge deleted, and who asked for it | |

## PHP

[Troubleshooting PHP](troubleshooting-php.md) has more about these.

| Number | Meaning | What to do |
|---|---|---|
| `E5000` | A pool runs | |
| `E5001` | A pool has new workers after a reload | |
| `E5002` | A pool has stopped | |
| `E5003` | A pool could not start or reload | |
| `E5010` | A PHP worker ended with an error. Another takes its place | |
| `E5011` | A PHP worker could not be started | |
| `E5012` | A line that PHP itself wrote | |
| `E5020` | A pool does not answer or is not trusted, or answers again | |
