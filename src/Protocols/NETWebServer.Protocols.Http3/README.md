# NETWebServer.Protocols.Http3

HTTP/3 frames and settings (RFC 9114) and header compression (QPACK, RFC 9204). Bytes in, results out. QUIC itself (RFC 9000) comes from .NET and MsQuic.

- **Input trusted:** none. Clients are anonymous.
- **Limits enforced:** none of its own besides the size of numbers. The caller limits the size of a header block before it is decoded; the work here grows only with that size.
- **Must not:** use sockets, files, threads or the clock. It does not check whether headers make a valid request; `NETWebServer.Http.Server` does.

There is no table of earlier headers in either direction. The server announces a table of size zero, so every header block can be decoded by itself: no block waits for another, no client can make the server keep memory for its headers, and compression reveals nothing about earlier requests. It costs some bytes for each request. The strings use the same Huffman code as HTTP/2, which is why this project refers to `NETWebServer.Protocols.Http2`.
