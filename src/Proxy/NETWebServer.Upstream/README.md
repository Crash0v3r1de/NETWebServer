# NETWebServer.Upstream

Connections to the servers behind the proxy: finding their addresses, choosing one, keeping connections open, and speaking HTTP/1.1 and HTTP/2 as a client. It knows nothing about client requests, so other parts of the server can use it for their own requests.

- **Input trusted:** none. Responses are parsed as strictly as requests, and a DNS answer counts only if it repeats the question.
- **Limits enforced:** connections for each server, requests waiting for one, idle connections, size of a response head, informational responses before the real one, and a time limit for every wait.
- **Choosing a server** (`Balancing`): the same choices as nginx, request by request. `tests/NETWebServer.Proxy.Tests/nginx-balancing.json` holds what nginx did. All methods ask `UpstreamGroup.CanUse`, so failures, health checks, the circuit breaker and limits mean the same everywhere.
- **A server is left out** after `MaxFails` failures, by health checks (`Health`), or by the circuit breaker, which never takes out more than a set share of the servers.
- **A request is sent again only within a budget,** so that one failure does not become too much work for the servers that are left.
- **A sticky client proves its server with a token** that only this process, or whoever has the key file, can make. It says nothing about the address behind it.
- **A connection is used again only if its last response ended exactly where its framing said.** Extra bytes, an error or a timeout close it. A waiting connection that has something to read is closed too, because nothing was asked for. Otherwise one client could get another client's response.
- **A connection with TLS is shared only by requests with the same TLS settings and server name.**
- **Servers that do not speak HTTP** get a `Translator`, which turns their answers into the CGI form of a response. Such a connection is never shared with HTTP requests.
- **HTTP/2 is a `Translator` too** (`Http2Client`): it takes the HTTP/1.1 request that the proxy writes and gives back an HTTP/1.1 response, so retries, cache and limits have one form to work with. Header names and values are checked before they become text. One request at a time uses a connection. `WasRefused` means that the server has not begun with a request, so any method may be sent again.
- **Names are looked up again when their time to live ends.** If the lookup fails, the known addresses stay in use.
- **Must not:** know about client connections, locations or the configuration format.
