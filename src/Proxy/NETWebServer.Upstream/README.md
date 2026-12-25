# NETWebServer.Upstream

Connections to the servers behind the proxy: finding their addresses, choosing one, keeping connections open, and speaking HTTP/1.1 as a client. It knows nothing about client requests, so other parts of the server can use it for their own requests.

- **Input trusted:** none. Responses are parsed as strictly as requests, and a DNS answer counts only if it repeats the question.
- **Limits enforced:** connections for each server, requests waiting for one, idle connections, size of a response head, informational responses before the real one, and a time limit for every wait.
- **A connection is used again only if its last response ended exactly where its framing said.** Extra bytes, an error or a timeout close it. A waiting connection that has something to read is closed too, because nothing was asked for. Otherwise one client could get another client's response.
- **A connection with TLS is shared only by requests with the same TLS settings and server name.**
- **Servers that do not speak HTTP** get a `Translator`, which turns their answers into the CGI form of a response. Such a connection is never shared with HTTP requests.
- **Names are looked up again when their time to live ends.** If the lookup fails, the known addresses stay in use.
- **Must not:** know about client connections, locations or the configuration format.
