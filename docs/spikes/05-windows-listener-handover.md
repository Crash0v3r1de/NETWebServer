# Spike 05: Handing a listening socket to a new process on Windows

**Question.** Can an old process pass its listening socket to a new one while clients keep connecting, without losing connections? Does it work in AOT, and after the listener has been used with asynchronous accepts?

**What was run.** On Windows 11, two processes connected by a named pipe (`CurrentUserOnly`). The new process sends its process ID; the old one calls `Socket.DuplicateAndClose` and returns the `SocketInformation`; the new one builds a `Socket` from it and confirms. The old process then finishes its open connections and exits.

16 clients connected in a loop to loopback, each sending 5 bytes and reading the server's process ID. Two accept methods were compared:

- **async:** `AcceptAsync`, which ties the listener to the process's I/O completion port.
- **poll:** a dedicated thread using `Poll(50 ms)` and then `Accept`. It stops before the handover.

## Result: works if the new process does not use `AcceptAsync` on a listener that was already used that way

| Old | New | Build | Handovers | Connections | Failed |
|---|---|---|---|---|---|
| poll | poll | AOT | 1 | 1,802 | 0 |
| poll | poll | AOT | 6 in a row | 5,537 | 0 |
| poll | poll | AOT | 40 in a row | 31,010 | 0 |
| poll | poll | JIT | 6 in a row | 6,712 | 0 |
| poll | async | AOT | 1, run twice | 1,798 and 1,781 | 0 |
| async | poll | AOT | 1, run 6 times | about 1,790 each | 0 |
| async | async | AOT and JIT | 1 | | **Fails**: the new process cannot accept, and all later connections are refused |

The error in the last case is `InvalidOperationException: Asynchronous operations are not allowed on this socket. The underlying OS handle might have been already bound to an IO completion port.` The binding belongs to the socket itself and survives the handover. The slowest connection in the working cases took 16 ms.

## Code to reuse

```csharp
// old process: stop the accept thread, then
SocketInformation si = listener.DuplicateAndClose(newProcessId);
// send si.ProtocolInformation (bytes) and (int)si.Options over the pipe, wait for confirmation, drain, exit

// new process
var listener = new Socket(new SocketInformation { ProtocolInformation = bytes, Options = (SocketInformationOptions)options });

// accept thread, on Windows
while (!stopping)
    if (listener.Poll(50_000, SelectMode.SelectRead)) Dispatch(listener.Accept());
```

Accepted sockets are new handles, so they use normal asynchronous I/O.

### Keeping the old listener until the new process is ready

With `WSADuplicateSocketW` the old process keeps its own handle. In an AOT test the new process was killed twice, once before it took the socket and once after it had accepted a connection. The old process accepted the next connection both times.

```csharp
[LibraryImport("ws2_32.dll", SetLastError = true)]
internal static partial int WSADuplicateSocketW(SafeSocketHandle s, int processId, [Out] byte[] info);  // 628 bytes

// old process: WSADuplicateSocketW(listener.SafeHandle, newProcessId, info) == 0, then send info
// new process: new Socket(new SocketInformation { ProtocolInformation = info, Options = SocketInformationOptions.Listening })
```

## Consequences

- An upgrade without lost connections is possible on Windows, in AOT. It can move from "short restart" to a planned feature.
- To keep it possible, **the Windows accept loop should not call `AcceptAsync` on the listener**. Use an accept thread per listener. This belongs behind the listener interface in `NETWebServer.Net`, and its cost must be compared with `AcceptAsync` in M1.
- If M1 shows that `AcceptAsync` is needed for speed, only one handover is possible, and the new process must use the accept thread.
- **Production code should not use `DuplicateAndClose`.** It closes the old process's handle at once, so if the new process fails before taking the socket, the listener is lost. Duplicating to the own process first does not give a safe second copy either: that was tried, and the kept copy stopped accepting. Use `WSADuplicateSocketW` instead (below), which needs one P/Invoke in `NETWebServer.Platform`.
- The pipe gives control of the listening socket. It needs the same access restrictions as the control socket.
- Under the Windows service manager, a service is one process. How a new process takes over as the service still has to be designed.

## Not tested

- Running as a Windows service, or with different accounts for the two processes.
- `WSADuplicateSocketW` under continuous load. The load runs above used `DuplicateAndClose`; the kill test used single connections.
- A crash of the old process during the handover.
- High connection rates, IPv6, UDP (QUIC) sockets, and older Windows versions. The clients made roughly 800 connections per second.
