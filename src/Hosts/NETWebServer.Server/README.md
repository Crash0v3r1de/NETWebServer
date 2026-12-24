# NETWebServer.Server

The `netwebserver` program: command line, start and stop, and the list of what the server contains (`Features.cs`).

- **Input trusted:** the command line. Configuration goes through `NETWebServer.Configuration`.
- **Must not:** contain protocol or feature code, start processes, or read settings from environment variables. The one exception is systemd's own variables, which are read in `NETWebServer.Platform`.
