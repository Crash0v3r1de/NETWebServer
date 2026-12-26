# NETWebServer.Logging

Error, access and audit logs, written to files, to standard error or to a syslog server.

- **Input trusted:** none. Text from clients must be escaped with `LogEscape` before it reaches a channel; `ErrorLog` does this itself.
- **Limits enforced:** fixed buffers for each log and up to 8 MB more while the disk is behind, all charged to the memory budget, and a limit on repeated messages.
- **Slow or full disks:** request threads never write to disk. When buffers are full an access log drops and counts entries (or waits, if chosen). An audit entry is on the disk before the command it describes is answered.
- **One busy log cannot hold up the others:** the log thread takes from each only what is there at that moment.
- **Syslog:** one datagram for each entry, over UDP or a local socket. A server that does not answer costs entries, never time, and they are counted. UDP is neither encrypted nor confirmed, so the audit log always stays a file.
- **Audit log:** every line ends with a hash over itself and the line before. This shows damage and careless changes. It does not stop somebody who can write the file from making a new chain, so copy it to another computer if that matters.
- **Must not:** know about HTTP. `NETWebServer.Http` compiles `log_format`.
