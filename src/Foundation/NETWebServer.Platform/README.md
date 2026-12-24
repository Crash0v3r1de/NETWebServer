# NETWebServer.Platform

Everything that differs between Windows and Linux: system limits, protocol support and talking to the service manager.

- **Input trusted:** the operating system and the service manager.
- **Limits enforced:** none.
- **Must not:** start processes. That belongs to `NETWebServer.Platform.Process`, which the web server never references.

## P/Invoke

This is one of the two projects allowed to use P/Invoke and `unsafe`. Each entry is listed here with the reason for it.

| Function | System | Reason |
|---|---|---|
| `open` | Linux | .NET has no way to open a file with `O_APPEND`, which keeps log entries whole (`AppendFile`) |

`AllowUnsafeBlocks` is on only for the code that `LibraryImport` generates. There is no hand-written unsafe code.
