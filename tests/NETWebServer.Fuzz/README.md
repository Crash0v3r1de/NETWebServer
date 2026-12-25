# Fuzzing

A small coverage-guided fuzzer. SharpFuzz adds coverage counters to a copy of the parser assemblies; the loop in `Program.cs` changes inputs, keeps those that reach new code, and stops at the first failure.

| Target | Checks |
|---|---|
| `http1-head` | Same answer as the oracle in `Http1Oracle.cs`, whole and in random pieces |
| `http1-chunked` | The same, for chunked bodies |
| `http1-response` | Same result whole and in random pieces, only valid headers, never two lengths |
| `cgi-response` | The same for the form that applications send, which never allows another request on the connection |
| `fastcgi` | The same data whole and in random pieces, and every call makes progress |
| `memcached` | Keys are always safe to send, and an answer counts only for the key that was asked for |
| `dns` | Any answer is read without a failure, and gives only valid addresses and names |
| `preface` | The PROXY protocol: a start never gives another result than the whole |
| `cache-file` | A changed file is refused, and one with correct checksums gives back what was written |
| `cache-headers` | What the headers of a response forbid is never stored, whatever stands beside it |
| `hpack` | Header blocks of HTTP/2 that build on each other are read or refused, and keep their meaning when written again |
| `http3` | Header blocks, settings and frames of HTTP/3 are read or refused, and keep their meaning when written again |
| `client-hello` | The first message of TLS: a start never gives another result than the whole, and names have only valid characters |
| `jwt` | Tokens and key sets are read or refused, only a real signature counts, and no token is good after its end |
| `config` | Parses or refuses with a position, writes back the same bytes, and finishes quickly |

Run it with `tools/build/fuzz.ps1` or `fuzz.sh`:

```text
fuzz.ps1 -Target http1-head -Minutes 60
```

- `corpus/<target>/` holds the starting inputs, one file each.
- A failing input is written to `artifacts/<system>/fuzz/<target>/failures/`. Add it to the parser's unit tests with the fix.
- An input that takes longer than two seconds counts as a hang.
