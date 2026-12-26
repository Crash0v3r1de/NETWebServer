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
| `openat2`, `open`, `statx`, `readlink` | Linux | Content files (`ContentFile`): open without waiting for pipes and without following links, or else check the type and real path of what was opened |
| `send`, `sendfile` | Linux | Send files without copying them (`FileSender`). .NET does it only for a `FileStream` of its own |
| `geteuid` | Linux | Local sockets accept commands only from this account and root (`LocalSocket`) |
| `CreateFileW`, `GetFileType`, `GetFileInformationByHandle`, `GetFinalPathNameByHandleW` | Windows | Content files: open the exact name without the clean-up of dots, spaces and device names, then check the real name |
| `StartServiceCtrlDispatcherW`, `RegisterServiceCtrlHandlerExW`, `SetServiceStatus` | Windows | Run as a service (`WindowsService`); .NET has this only in a package |
| `CreateFileW`, `GetSecurityInfo`, `PeekNamedPipe`, `LocalFree` | Windows | Connect to a pipe of another account so that it cannot act as this one, and check who owns it (`LocalPipe`) |
| `OpenSCManagerW`, `OpenServiceW`, `QueryServiceConfigW`, `QueryServiceConfig2W`, `CloseServiceHandle` | Windows | Read how the service of a PHP pool is set up (`ServiceAccount`); .NET has this only in a package |
| `statx` | Linux | The owner and group of a key file (`OtherAccount`), which .NET does not tell |
| `SSL_CTX_ctrl`, `CRYPTO_get_ex_new_index` (OpenSSL) | Linux | Idle TLS connections release their buffers, about 33 KB each (`OpenSslSettings`); .NET has no setting for it |
| `SSL_CTX_set_client_hello_cb`, `SSL_client_hello_get0_ciphers`, `SSL_clear_options` (OpenSSL) | Linux | The client's order decides about the cipher (`OpenSslSettings`); the setting in .NET would end the use of earlier sessions |
| `malloc_trim` | Linux | Give memory back after many connections have ended (`LowMemory`) |
| `RegisterEventSourceW`, `ReportEventW`, `DeregisterEventSource` | Windows | Report why a service could not start, before its own log is open |

`AllowUnsafeBlocks` is on for the code that `LibraryImport` generates. There is hand-written unsafe code in two places:

- `PromptWork`: .NET takes work with the rank of finished network operations only through a pointer to a `NativeOverlapped`, which it makes and frees itself.
- `OpenSslSettings`: the OpenSSL functions are called through pointers, because they must come from the copy of OpenSSL that .NET has loaded. OpenSSL calls back into two functions. One sets options on a new context. The other reads the client's list of ciphers, which OpenSSL has checked and keeps until the function returns, and clears one option.
