# NETWebServer.Http

The request model, phases, variables, access log and `http` configuration. It is the same for every HTTP version: a connection project supplies an `HttpExchange`, and features supply phase handlers.

- **Input trusted:** heads that a protocol parser has already accepted. Paths, header values and queries are still client data.
- **Limits enforced:** response header size, 10 internal redirects, 64 KB of worked-out values for each request, 100 ms for a regular expression that needs backtracking, and path rules (`PathNormalizer`).
- **Paths are decoded and normalised once.** Matching, access rules and file lookup all use that one form.
- **A value is never cut off.** A rewritten path, header or map source that is too long ends the request with an error.
- **Regular expressions work on bytes**, as in nginx: a letter outside ASCII is several characters.
- **`::/0` contains no IPv4 address**, as in nginx. Use `all` for every address.
- **Must not:** read or write sockets.
