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
| `geteuid` | Linux | Local sockets accept commands only from this account and root (`LocalSocket`) |
| `CreateFileW`, `GetFileType`, `GetFileInformationByHandle`, `GetFinalPathNameByHandleW` | Windows | Content files: open the exact name without the clean-up of dots, spaces and device names, then check the real name |
| `StartServiceCtrlDispatcherW`, `RegisterServiceCtrlHandlerExW`, `SetServiceStatus` | Windows | Run as a service (`WindowsService`); .NET has this only in a package |
| `CreateFileW`, `GetSecurityInfo`, `PeekNamedPipe`, `LocalFree` | Windows | Connect to a pipe of another account so that it cannot act as this one, and check who owns it (`LocalPipe`) |
| `OpenSCManagerW`, `OpenServiceW`, `QueryServiceConfigW`, `QueryServiceConfig2W`, `CloseServiceHandle` | Windows | Read how the service of a PHP pool is set up (`ServiceAccount`); .NET has this only in a package |
| `statx` | Linux | The owner and group of a key file (`OtherAccount`), which .NET does not tell |
| `RegisterEventSourceW`, `ReportEventW`, `DeregisterEventSource` | Windows | Report why a service could not start, before its own log is open |

`AllowUnsafeBlocks` is on for the code that `LibraryImport` generates. The only hand-written unsafe code is in `PromptWork`: .NET takes work with the rank of finished network operations only through a pointer to a `NativeOverlapped`, which it makes and frees itself.
