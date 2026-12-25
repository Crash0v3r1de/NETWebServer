# NETWebServer.Protocols.Preface

Reads what comes before the first byte of the real connection. Bytes in, results out.

- `ProxyHeader`: the PROXY protocol, versions 1 and 2, which a load balancer sends.
- `ClientHello`: the first message of a TLS client, for finding a server by name without decrypting anything.

- **Input trusted:** none. For the PROXY protocol the caller must first check that the connection comes from a configured load balancer, because the header can claim any client address.
- **Limits enforced:** 107 bytes for version 1, 536 for version 2, and 16 KB for the first message of TLS.
- **Whatever two programs could read differently is refused:** repeated extensions, several names, and lengths that do not fit. Otherwise a client could show one name to the proxy and another to the server.
- **Must not:** use sockets, files, threads or the clock. It must not guess: a connection without a valid header is refused.
