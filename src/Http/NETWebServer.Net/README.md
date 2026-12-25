# NETWebServer.Net

Listeners, connections and connection limits. TLS is a separate project on top of `Transport`.

- **Input trusted:** none. Addresses come from the operating system; nothing in the data is parsed here.
- **Limits enforced:** total connections, connections per client (per /64 network for IPv6), and refusing new connections when memory is nearly used up.
- **Named pipes** (`PipeTransport`, Windows only) look like any other connection. The account that made the pipe is checked before anything is sent.
- **Network errors are values, not exceptions,** because clients can cause them at will.
- **Two things differ on Windows:** a listen queue of more than 200 has to be asked for in a special way (`Listener.QueueLength`), and .NET runs finished network operations before other queued work. New connections would wait for seconds while busy ones use all processors, so they start through `PromptWork`, and everybody who waits is accepted in one go.
- **Must not:** know about HTTP or TLS.
