# NETWebServer.Http.Access

Decides who may ask for something and how often (`allow`, `deny`, `limit_req`, `limit_conn`, `quota`), and adds response headers (`add_header`, `expires`).

- **Input trusted:** the client address of the connection. Keys built from headers are only as good as the header.
- **Limits enforced:** zones have a fixed size (see `NETWebServer.Store`). A request that is refused by one `limit_req` is not counted by the others.
- **`$binary_remote_addr` holds the /64 network of an IPv6 client.** One customer usually controls that many addresses and could otherwise avoid every limit. nginx uses the whole address.
- **A key that is too long refuses the request.** nginx skips the limit.
- **A quota whose limit is not a number refuses the request** with status 500. A request that one quota refuses does not count for the others.
- **A full `limit_conn` zone refuses new clients,** as in nginx, because forgetting a count would lift the limit.
- **`add_header` in a block replaces the headers of the outer block,** as in nginx. `add_header_inherit merge` keeps them.
- **Must not:** let a header value from the client start a new header line. Such a request gets status 400.
