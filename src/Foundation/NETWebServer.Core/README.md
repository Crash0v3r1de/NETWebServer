# NETWebServer.Core

Buffers, timers, the memory budget and small byte helpers used by every other project.

- **Input trusted:** none is parsed here.
- **Limits enforced:** the global memory budget; buffer leases that reject double return and use after return.
- **Clocks:** `Environment.TickCount64` for timeouts, `PreciseTime` for anything shorter than a second.
- **Must not:** reference any other project, do I/O, or use `unsafe`.
