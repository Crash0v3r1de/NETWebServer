# NETWebServer.Net

Listeners, connections and connection limits. TLS is a separate project on top of `Transport`.

- **Input trusted:** none. Addresses come from the operating system; nothing in the data is parsed here.
- **Limits enforced:** total connections, connections per client (per /64 network for IPv6), and refusing new connections when memory is nearly used up.
- **Named pipes** (`PipeTransport`, Windows only) look like any other connection. The account that made the pipe is checked before anything is sent.
- **Network errors are values, not exceptions,** because clients can cause them at will.
- **Two things differ on Windows:** a listen queue of more than 200 has to be asked for in a special way (`Listener.QueueLength`), and new connections start through `PromptWork`, because they would otherwise wait for seconds while busy connections use all processors.
- **Must not:** know about HTTP or TLS.
