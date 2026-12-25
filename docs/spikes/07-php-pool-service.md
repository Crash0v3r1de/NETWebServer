# Spike 07: PHP under a service account of its own

**Question.** Can PHP run on Windows under an account that Windows manages, without privileges and with a `restricted` identity? Can the web server make sure who is at the other end of the pipe? Does PHP-FPM run without root under a strict systemd unit?

**What was run.** Windows 10 and Windows Server 2019 with PHP 8.6.1, and Ubuntu 26.04 (systemd 259) with PHP 8.5.4, each on two computers. `tests/php-pools` sets up two pools and tries from a script in one of them to reach everything else.

## Result: works

| Question | Windows | Linux |
|---|---|---|
| Account without password | `NT SERVICE\NETWebServerPhp-NAME`; Windows makes and deletes it with the service | A system user, made by the script |
| Privileges | Only `SeChangeNotifyPrivilege` | None, `NoNewPrivileges` |
| Writes outside its own folders | Blocked, with `sidtype restricted` also where every user may write | Blocked (`ProtectSystem=strict`) |
| Attempts to reach anything else | All 38 fail | All 50 fail |
| 100,000 requests from another computer with two reloads | 0 lost, 254 workers replaced | 0 lost |
| WordPress | Works | Works |

## What was learned about PHP

- **`php-cgi.exe` answers FastCGI on a named pipe only if it has no output handles at all.** With a log file or `NUL` as output it takes the request for plain CGI, answers nothing and ends.
- **It ends gracefully** when the event whose handle is in `_FCGI_SHUTDOWN_EVENT_` is set. After `PHP_FCGI_MAX_REQUESTS` it ends by itself. The pipe stays open in the supervisor, so clients wait and do not fail.
- **The opcode cache is shared** between the workers of a pool, also with a restricted identity.
- **PHP 8.6 needs a newer Visual C++ runtime** than a fresh Windows 10 or Server 2019 has. Without it PHP ends with code `0xC0000135` and no message.
- **PHP-FPM opens its socket some time after it starts.** The pool reports that it is ready only after the socket answers.
- **`MemoryDenyWriteExecute` cannot be used:** PHP compiles regular expressions while it runs.

## What was learned about the systems

- **A moved file keeps its permissions on Windows.** The web server could not read uploads until it got the right to read files in the temporary folder of the pool.
- **On Server 2019, files that a pool creates belong to it for good.** The root of the system drive has a rule for "creator owner" that folders below it inherit, so each new file gets a rule for the account of the pool, which outlives the pool. `Remove-PhpPool.ps1` gives such files to the administrators and removes the rule.
- **A pool can make a junction that leads back to its own folder.** `Get-ChildItem -Recurse` of Windows PowerShell follows it without end. The scripts walk through folders themselves and never enter a link.
- **The `test` program of Ubuntu 26.04 looks only at the first group of an account.** A check of permissions with it says "no access" where there is some. The scripts ask the shell or `find`.
- **`TemporaryFileSystem=` with `BindReadOnlyPaths=`** hides the configuration of the web server from the service completely, so a key with wrong permissions stays out of reach.
