# Checks in real browsers

`site/checks.js` runs in Chrome and Firefox and uses the server the way pages do: many files at once, large downloads with a checksum, ranges, compression, uploads, cookies, downloads given up half-way, slow reading, server-sent events, WebSocket, pauses longer than `keepalive_timeout`, and ten seconds of steady requests. It reports each result as a request to `/report`, which the server writes to `report.log` together with the protocol and cipher of the connection.

| File | Purpose |
|---|---|
| `site/` | The page |
| `backend.py` | The server behind the proxy. With `make` it also writes the files for the page |
| `server.conf`, `site.conf` | The configuration. Port 443 has HTTP/1.1, 2 and 3, port 8443 has HTTP/2 with an RSA certificate, port 9443 only HTTP/1.1 |
| `open.sh`, `open.ps1` | Open an address in a new headless browser on Linux or Windows |
| `firefox.js` | Settings for Firefox |

## Running it

1. **Certificates:** make an authority of your own for the test, and with it `ecdsa.pem` and `rsa.pem` with keys, for a name such as `server.test` and `*.server.test`. Give the name an address on every client, in its `hosts` file.
2. **Server:** put the files in one folder, replace the words in capitals in both `.conf` files, and start the server behind the proxy and then NETWebServer:

   ```
   python3 backend.py 127.0.0.1 18090 site make
   netwebserver -c FOLDER/netwebserver.conf
   ```
3. **Clients:** add the authority to the certificates that the system trusts. On Linux, Chrome reads them from `~/.pki/nssdb` (`certutil -d sql:$HOME/.pki/nssdb -A -t C,, -n test -i ca.pem`), and Firefox takes them from a policy file.
4. Open the page. It closes the browser when it is done:

   ```
   ./open.sh chrome  "https://server.test/?run=NAME&want=h3"
   ./open.sh firefox "https://server.test:8443/?run=NAME&want=h2"
   ./open.sh firefox "https://server.test:9443/?run=NAME&want=http/1.1"
   ```

`want` is the protocol that the browser must end up with. `only=TEXT` runs one check, and `part=speed` measures times instead.

**Use an authority of your own only on machines for tests.** Whoever has its key can pretend to be any site there.
