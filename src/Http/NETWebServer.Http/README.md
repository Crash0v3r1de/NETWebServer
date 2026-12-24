# NETWebServer.Http

The request model, phases, variables, access log and `http` configuration. It is the same for every HTTP version: a connection project supplies an `HttpExchange`, and features supply phase handlers.

- **Input trusted:** heads that a protocol parser has already accepted. Paths, header values and queries are still client data.
- **Limits enforced:** response header size, internal redirects, and path rules (`PathNormalizer`).
- **Paths are decoded and normalised once.** Matching, access rules and file lookup all use that one form.
- **Must not:** read or write sockets.
