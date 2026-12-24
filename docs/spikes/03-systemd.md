# Spike 03: systemd socket activation and notifications

**Question.** Can managed code accept on a socket inherited from systemd, does a restart keep connections waiting instead of refusing them, and do readiness and reload notifications work?

**What was run.** An AOT program under systemd 255 *user* units on WSL2 Ubuntu, with a `.socket` unit (`Backlog=1024`) on loopback and `MemoryDenyWriteExecute=yes`. A client with 16 threads connected continuously. Each reply carried the server's process ID.

## Result: works

**Restart under load**

| Case | Connections | Failed | Slowest |
|---|---|---|---|
| Socket unit kept; two `restart` calls and one `SIGKILL` in 9 s | 16,723 across 4 processes | **0** | 1.72 s |
| Control: the service binds for itself; one `restart` | 1,379 | **10 refused** | not measured |

The service deliberately took about 1.7 s to stop, and new connections waited for that long. The first process was started by the first connection.

**Notifications**

| Check | Result |
|---|---|
| `Type=notify`, `READY=1` with `STATUS=` | Unit becomes active, status is shown |
| `Type=notify-reload`, `RELOADING=1` with `MONOTONIC_USEC=`, then `READY=1` | `systemctl reload` returns in 0.30 s, matching the 0.3 s of simulated work |
| `Type=notify-reload`, `RELOADING=1` **without** `MONOTONIC_USEC` | Reload **fails with a timeout** (after 5 s as configured); the service keeps running |
| Abstract address (`@name`) | Received by a test listener |
| `NOTIFY_SOCKET` not set | Skipped cleanly |
| `NOTIFY_SOCKET` pointing at a missing path | `SocketException`, which ended the test program because nothing caught it |

`Stopwatch.GetTimestamp()` agrees with `CLOCK_MONOTONIC`, so no P/Invoke is needed for the timestamp.

**The inherited descriptor leaks into child processes.** systemd passes it without close-on-exec, and a child started with `Process.Start` still had the listening socket open. Setting `FD_CLOEXEC` with `fcntl` fixed it. That needs one P/Invoke, because the base library does not expose it.

## Code to reuse

```csharp
static List<Socket> TakeInheritedSockets()
{
    var list = new List<Socket>();
    var pid = Environment.GetEnvironmentVariable("LISTEN_PID");
    var fds = Environment.GetEnvironmentVariable("LISTEN_FDS");
    foreach (var v in new[] { "LISTEN_PID", "LISTEN_FDS", "LISTEN_FDNAMES", "LISTEN_PIDFDID" })
        Environment.SetEnvironmentVariable(v, null);          // children must not see them
    if (!int.TryParse(pid, out var p) || p != Environment.ProcessId || !int.TryParse(fds, out var n))
        return list;
    for (int fd = 3; fd < 3 + n; fd++)
    {
        // Platform: fcntl(fd, F_SETFD = 2, FD_CLOEXEC = 1)
        list.Add(new Socket(new SafeSocketHandle(fd, ownsHandle: true)));  // family, type and bound state are detected
    }
    return list;
}

static bool Notify(string state)
{
    var path = Environment.GetEnvironmentVariable("NOTIFY_SOCKET");
    if (string.IsNullOrEmpty(path) || (path[0] != '/' && path[0] != '@')) return false;
    if (path[0] == '@') path = "\0" + path[1..];
    using var s = new Socket(AddressFamily.Unix, SocketType.Dgram, ProtocolType.Unspecified);
    s.SendTo(Encoding.UTF8.GetBytes(state), new UnixDomainSocketEndPoint(path));   // catch SocketException
    return true;
}

static long MonotonicUsec() => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
// reload: Notify($"RELOADING=1\nMONOTONIC_USEC={MonotonicUsec()}"); ... Notify("READY=1");
```

## Consequences

- Socket activation covers binary upgrades on Linux. New connections wait for the whole stop time of the old process, so a stopping process should close its listener at once. The remaining wait comes from systemd, which starts the new process only after the old one exits, so **a long drain delays all new connections**. The drain time needs a limit in the unit.
- Send `MONOTONIC_USEC` always. `Type=notify-reload` needs systemd 253 or later. For older systems use `Type=notify` with `ExecReload` sending `SIGHUP`; the reload by signal worked, but systemd then does not report whether it succeeded.
- After a failed configuration reload, still send `READY=1` with a `STATUS=` text, because the old configuration keeps running.
- Set close-on-exec before any child process starts. This matters for PHP pools.
- Notification failures must be logged, never fatal.
- These variables are the systemd protocol, not configuration, so they do not conflict with the rule against environment configuration.

## Not tested

- System units, privileged ports, several sockets in one unit, IPv6, UDP and Unix sockets passed by systemd.
- systemd versions older than 255, `WATCHDOG=1`, and `FDSTORE`.
