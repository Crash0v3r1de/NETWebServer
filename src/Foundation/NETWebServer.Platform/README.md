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
| `open`, `statx`, `readlink` | Linux | Content files (`ContentFile`): open without waiting for pipes, then check the type and real path of what was opened |
| `CreateFileW`, `GetFileType`, `GetFileInformationByHandle`, `GetFinalPathNameByHandleW` | Windows | Content files: open the exact name without the clean-up of dots, spaces and device names, then check the real name |

`AllowUnsafeBlocks` is on only for the code that `LibraryImport` generates. There is no hand-written unsafe code.
