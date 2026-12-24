# NETWebServer.Protocols.Http1

HTTP/1.1 message syntax: request heads, chunked bodies and response heads. Bytes in, results out.

- **Input trusted:** none. Every byte comes from an anonymous client.
- **Limits enforced:** request head size, header count, chunk extension size, trailer size and count, chunk size.
- **One interpretation:** there is no lenient mode. Anything ambiguous is an error, and every error must close the connection.
- **Must not:** use sockets, files, threads or the clock. It must not allocate for each request.

Both parsers can be fed at any split point and give the same result. Tests and the fuzz target check this.
