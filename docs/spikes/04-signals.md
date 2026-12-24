# Spike 04: Signals in an AOT build on Linux

**Question.** Can `SIGHUP`, `SIGQUIT`, `SIGTERM` and `SIGUSR1` be handled in an AOT build without P/Invoke?

**What was run.** An AOT program that registers handlers with `PosixSignalRegistration`, on WSL2 Ubuntu x64. Signals were sent with `kill`, and with `systemctl --user kill` for `SIGQUIT` and `SIGHUP`.

## Result: works, without P/Invoke

`SIGUSR1` has no name in the `PosixSignal` enum, but its raw number is accepted.

| Signal | Registered as | Result |
|---|---|---|
| `SIGHUP`, `SIGQUIT`, `SIGTERM` | Enum names | Delivered. With `Cancel = true` the process continues, and it exited with code 0 through its own shutdown |
| `SIGUSR1`, `SIGUSR2` | `(PosixSignal)10`, `(PosixSignal)12` | Delivered, repeatedly |
| 9 and 19 (`SIGKILL`, `SIGSTOP`) | Raw | `IOException` on registration |
| 1000 | Raw | `PlatformNotSupportedException` |

**Without a handler** the default action applies: exit codes 138 (`SIGUSR1`), 129 (`SIGHUP`), 143 (`SIGTERM`) and 131 (`SIGQUIT`).

Three behaviours to design for:

- **A signal before registration kills the process.** `SIGUSR1` sent immediately after launch ended the program in 5 of 5 tries.
- **Signals merge.** Of 100 `SIGUSR1` sent in a tight loop, 69 reached the handler.
- **Ignored signals stay ignored.** If the parent started the process with a signal ignored, registration succeeds but the handler never runs. This happened with `SIGHUP` under `nohup`, and with `SIGQUIT` when a shell script started the program with `&`. Under systemd, both signals arrived normally.

## Code to reuse

```csharp
_registrations.Add(PosixSignalRegistration.Create(PosixSignal.SIGHUP, c => { c.Cancel = true; RequestReload(); }));
if (OperatingSystem.IsLinux())
    _registrations.Add(PosixSignalRegistration.Create((PosixSignal)10, c => { c.Cancel = true; RequestReopenLogs(); }));
```

## Consequences

- Register all signals first in `Main`, before reading the configuration, and act on them once startup is done. Keep the registration objects referenced for the life of the process.
- Handlers should only set a flag or signal a worker. Reload and reopen must give the same result when run once or several times.
- Raw number 10 is `SIGUSR1` on Linux x64 and arm64. The number is not portable to other Unix systems, so the code is limited to Linux.
- Scripts that test `SIGQUIT` must not start the server with a plain `&`. Use a systemd unit or `env --default-signal=QUIT`.
- The planned `netwebserver -s quit` over the control socket does not depend on signals, so it is the fallback where one is ignored.

## Not tested

- arm64, and signals during a blocked or exhausted thread pool.
- Windows, where the control socket is used instead.
