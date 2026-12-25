# NETWebServer.Protocols.Preface

Reads what a load balancer can send before the first byte of the real connection: the PROXY protocol, versions 1 and 2. Bytes in, results out.

- **Input trusted:** none here. The caller must first check that the connection comes from a configured load balancer, because the header can claim any client address.
- **Limits enforced:** 107 bytes for version 1 and 536 for version 2.
- **Must not:** use sockets, files, threads or the clock. It must not guess: a connection without a valid header is refused.
