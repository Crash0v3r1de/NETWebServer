# NETWebServer.Protocols.Http2

HTTP/2 frames (RFC 9113) and header compression (HPACK, RFC 7541). Bytes in, results out.

- **Input trusted:** none. Clients are anonymous, and a server behind the proxy may be broken or taken over.
- **Limits enforced:** the size of the header table and of each table size update. The caller limits the size of a header block before it is decoded; the work here grows only with that size, whatever the block refers to.
- **Must not:** use sockets, files, threads or the clock. It does not check whether headers make a valid request; `NETWebServer.Http.Server` does.
- **After an error** in a header block the table is out of step with the other side, so the connection must end.

`HpackEncoder` never uses the table of the other side. That costs some bytes for each response, and needs neither memory for each connection nor an order between streams. nginx does the same.
