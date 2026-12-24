# NETWebServer.Platform

Everything that differs between Windows and Linux: system limits, protocol support and talking to the service manager.

- **Input trusted:** the operating system and the service manager.
- **Limits enforced:** none.
- **Must not:** start processes. That belongs to `NETWebServer.Platform.Process`, which the web server never references.

## P/Invoke

None yet. This is one of the two projects allowed to use P/Invoke and `unsafe`; each entry must be listed here with the reason for it. `AllowUnsafeBlocks` stays off until the first one is needed.
