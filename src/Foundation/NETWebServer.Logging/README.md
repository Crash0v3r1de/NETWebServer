# NETWebServer.Logging

Error, access and audit logs. Later milestones add metrics.

- **Input trusted:** none. Text from clients must be escaped with `LogEscape` before it reaches a channel; `ErrorLog` does this itself.
- **Limits enforced:** fixed buffers for each log, charged to the memory budget, and a limit on repeated messages.
- **Slow or full disks:** request threads never write to disk. When buffers are full an access log drops and counts entries (or waits, if chosen); the audit log always waits.
- **Must not:** know about HTTP. `NETWebServer.Http` compiles `log_format`.
