# NETWebServer.Http.Rewrite

The directives `rewrite`, `return`, `set`, `if`, `break`, `map`, `geo` and `split_clients`.

- **Input trusted:** the configuration. Paths, queries and headers in variables are client data.
- **Order:** the directives of one block run in the order they are written, as in nginx.
- **A rewritten path is normalised again,** so a variable can never add a `..` that leaves the root.
- **Groups and `$uri` are escaped** when they are put into a redirect or a query. nginx leaves that to the user.
- **Limits enforced:** ten internal redirects per request, 64 KB of computed values, linear-time regular expressions with a 100 ms timeout for the rest.
- **Differences from nginx:** `if` may contain only `return`, `rewrite`, `set` and `break`. `map` values are worked out each time they are used, as with nginx's `volatile`.
- **Must not:** read file contents. `if (-f …)` only asks whether a file exists.
