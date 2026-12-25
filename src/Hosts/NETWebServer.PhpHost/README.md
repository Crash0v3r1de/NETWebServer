# NETWebServer.PhpHost

`netwebserver-php-host` starts the PHP workers of one pool and keeps them running. The service manager starts it under the pool's own account, which has no administrator rights and is not the account of the web server.

- **Input trusted:** its configuration file and the service manager. The web server may ask for its state and for a reload, nothing else.
- **Must not:** contain TLS, HTTP or proxy code, read the configuration of the web server, or see requests. PHP gets the pipe or socket itself, and the requests go straight to it.

| File | |
|---|---|
| `HostOptions`, `Program` | Command line, checks of the account, service and terminal |
| `PhpProgram` | Finds PHP, checks its version, writes its settings |
| `Supervisor` | Starts workers, replaces them one after another, waits longer after each crash |
| `WorkerSlot` | What a worker is reached through: a pipe (Windows) or a socket (Linux), or PHP-FPM as a whole |
| `StatusServer` | Answers the web server |
| `IsolationCheck` | Refuses to start if this account can read what belongs to the web server |

A worker ends by itself after `max_requests`. Its pipe or socket stays open in this program, so clients wait for the next worker instead of failing.
