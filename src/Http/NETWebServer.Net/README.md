# NETWebServer.Net

Listeners, connections and connection limits. TLS will be a separate project on top of `Transport`.

- **Input trusted:** none. Addresses come from the operating system; nothing in the data is parsed here.
- **Limits enforced:** total connections, connections per client (per /64 network for IPv6), and refusing new connections when memory is nearly used up.
- **Network errors are values, not exceptions,** because clients can cause them at will.
- **Must not:** know about HTTP or TLS.
