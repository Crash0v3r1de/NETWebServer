# NETWebServer.Protocols.Cgi

The bytes of FastCGI, uwsgi, SCGI and memcached. No sockets, files or clocks.

- **Input trusted:** none. Answers of applications are read as strictly as requests of clients.
- `CgiEncoder` writes the parameters of a request. `FastCgiDecoder` takes the records of an answer apart. `MemcachedReply` reads the first line of an answer.
- **Must not:** decide which parameters are sent. That is the work of `NETWebServer.Proxy`.
