# NETWebServer.Http.Compression

Compresses responses while they are sent: `gzip`, `brotli` and the directives that tune them.

- **Input trusted:** nothing from the client except which encodings it accepts.
- **Limits enforced:** each compressed response is charged to the memory budget. When memory is short, responses are sent uncompressed.
- **Off by default,** as in nginx. Compressing pages that repeat client input next to a secret can reveal the secret over HTTPS (BREACH).
- **`Vary: Accept-Encoding` is always added** to a response that could have been compressed. nginx does it only with `gzip_vary on`.
- **Must not:** touch partial content (206), content that is already encoded, or responses marked `no-transform`.
