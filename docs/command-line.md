# Command line

```text
netwebserver [-c file] [-p prefix] [-t | -T | -s command | -v | -h]
netwebserver --check-audit file...
netwebserver --new-api-key name | --hash-password name
```

| Option | Meaning |
|---|---|
| `-p FOLDER` | Where relative paths start. By default the folder of the program |
| `-c FILE` | The configuration. By default `conf/netwebserver.conf` below that folder |
| `-t` | Checks the configuration and ends |
| `-T` | The same, and prints it with all included files |
| `-s COMMAND` | Tells the running server to do something, and waits for the result |
| `-v`, `-h` | Version, help |
| `--check-audit` | Checks that audit logs were not changed. The oldest file comes first |
| `--new-api-key`, `--hash-password` | Lines for the files of [`auth_api_key`](api-gateway.md#api-keys) and [`auth_basic`](api-gateway.md#names-and-passwords) |

**The commands need the same `-p` and `-c` as the server,** because these say where it can be reached. An installed service uses:

| | Options |
|---|---|
| Linux | `-p /var/lib/netwebserver -c /etc/netwebserver/netwebserver.conf` |
| Windows | `-p C:\ProgramData\NETWebServer` |

The exit code is 0 if it worked, 1 if not, and 2 for a wrong command line. There are no settings in environment variables.

## Daily work

| | Linux | Windows, as administrator |
|---|---|---|
| Start, stop | `systemctl start netwebserver` | `Start-Service NETWebServer` |
| State | `systemctl status netwebserver` | `Get-Service NETWebServer` |
| Apply a changed configuration | `systemctl reload netwebserver` | `netwebserver -s reload -p C:\ProgramData\NETWebServer` |
| Newest messages | `tail -f /var/log/netwebserver/error.log` | `Get-Content -Wait -Tail 20 C:\ProgramData\NETWebServer\logs\error.log` |
| Why it did not start | `journalctl -u netwebserver` | Event log, Applications, source `NETWebServer` |

On Windows, `netwebserver` is in `C:\Program Files\NETWebServer`.

Check as the account of the server, so that permissions are checked too:

```bash
sudo -u netwebserver netwebserver -t -p /var/lib/netwebserver -c /etc/netwebserver/netwebserver.conf
```

After an installation with `install.sh` the program is `/usr/local/lib/netwebserver/netwebserver`.

## Commands for the running server

| Command | Signal on Linux | What happens |
|---|---|---|
| `-s reload` | `HUP` | The new configuration is checked completely and then used. If anything is wrong, the old one stays and the reasons are shown. Nobody is cut off |
| `-s reopen` | `USR1` | Opens the log files again, after another program has moved them |
| `-s quit` | `QUIT` | Finishes the requests in progress, for at most `worker_shutdown_timeout` |
| `-s stop` | `TERM`, `INT` | Stops at once |
| `-s purge` | | Deletes stored responses, see [caching](caching.md#deleting-stored-responses) |

```bash
netwebserver -s purge pages all
netwebserver -s purge pages prefix "http://example.com/news/"
```

Only the account of the server and administrators can use them. Each is in the audit log. A reload changes everything except `backlog` of an address that is already open.

## Rotating logs

`log_rotate size=100m daily keep=14 gzip;` does it without other programs. With `logrotate` instead:

```text
/var/log/netwebserver/error.log /var/log/netwebserver/access.log {
    daily
    rotate 14
    compress
    delaycompress
    missingok
    notifempty
    create 0640 netwebserver netwebserver
    postrotate
        systemctl kill -s USR1 netwebserver
    endscript
}
```

Do not use both for the same files, and leave the audit log to `log_rotate`: its files must stay unchanged to be checked.

## Updating

| | |
|---|---|
| Package | Install the new one. It restarts the server only if the new version accepts the configuration |
| Script | Publish, then run `install.sh` or `install.ps1` again |

An update restarts the server. Requests in progress are finished, but new connections are refused for a moment. For no interruption at all, use two servers behind a load balancer.

## Checking the audit log

```bash
netwebserver --check-audit /var/log/netwebserver/audit.log
```

Each line contains a hash of the one before, so a changed or deleted line is found. Somebody who can write the file could still calculate all of it again; copy it to another machine if that matters.
