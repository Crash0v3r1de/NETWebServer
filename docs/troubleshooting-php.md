# When PHP does not work

Look at the error log of the web server first, then at the log of the pool.

| Log | Windows | Linux |
|---|---|---|
| Web server | `C:\ProgramData\NETWebServer\logs\error.log` | `/var/log/netwebserver/error.log` |
| Pool and messages of PHP | `C:\ProgramData\NETWebServer\php\NAME\log\pool.log` | `/var/lib/netwebserver-php/NAME/log/pool.log` |
| Pool that does not start | event log, Applications, source `NETWebServerPhp-NAME` | `journalctl -u netwebserver-php@NAME` |

## By what the browser shows

| Answer | Usual reason | What to do |
|---|---|---|
| 404 for a script that exists | The error log says why it "was not run": outside the document root, another ending, or in a `php_deny` folder | Correct `root` or `php_deny` |
| 404 for an uploaded file | The web server cannot read it, because it was moved from a folder with other permissions | Set the pool up again, then repair the file: `icacls FILE /reset`, or `chmod g+r FILE` |
| 403 | The web server cannot read the site | Set the pool up with the site, or see `docs/permissions.md` |
| 500 | The script failed | Log of the pool, or `php_value display_errors On` for a moment |
| 502 at once | The pool does not run, or the web server may not connect | `Get-Service NETWebServerPhp-NAME`, or `systemctl status netwebserver-php@NAME` |
| 502 after the first set-up on Linux | The web server is not in the group of the pool yet | `systemctl restart netwebserver` |
| 502 for one page only | The worker ended: memory, or a fault in an extension | The log of the pool has "worker N ended with code ..." |
| 503 | All workers are busy and the queue is full, or a request waited too long | Find slow scripts, then raise `workers` |
| 504 | The script took longer than `fastcgi_read_timeout` (60 s) | Raise it for that location |

## By message

| Message | Meaning |
|---|---|
| `has no service` / `has no account` | The pool was not set up. The message has the command. |
| `which can read the private key` | The key is readable for the pool. Let only the web server and administrators read it. |
| `is not separated from the web server` | The pool could read or change something that is not its own. The message says what. Set it up again. |
| `a library is missing, usually the Visual C++ runtime` | Install the current one from Microsoft. New versions of PHP need new versions of it. |
| `is not php-cgi.exe, but (cli)` | `php.exe` cannot serve requests. |
| `can be changed by ...` | PHP is in a folder that ordinary users can write to, such as `C:\php`. Move it to `C:\Program Files\PHP`. |
| `the next one starts in ... s` | Workers end again and again. The wait grows up to a limit, and gets short again when one stays alive. |
| `ended without serving a request` | Usually an extension or `php.ini` that PHP cannot load. Run `php-cgi -v`. |
| `the pool keeps its old settings` | The changed file has an error, or the new workers did not run. The old ones go on. |
| `the PHP project no longer fixes security problems` | Use a newer PHP, unless your distribution still repairs this one. |

`netwebserver-php-host --pool NAME -c conf/php/NAME.conf -t` tries out the settings and PHP without starting anything.
