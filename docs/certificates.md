# Certificates and keys

Certificates and keys are loaded from PEM files, with the same directives as in nginx. They work in `http` and `stream`, in the outer block or in each `server`.

```nginx
server {
    listen 443 ssl;
    server_name www.example.com;
    ssl_certificate      certs/www.pem;   # the certificate, then the CA's chain
    ssl_certificate_key  certs/www.key;
}
```

Relative paths start in the folder of the configuration file.

| Directive | File |
|---|---|
| `ssl_certificate` | The certificate of the server **first**, then the intermediate certificates of the CA. Browsers get what is in this file |
| `ssl_certificate_key` | The private key. It may be in the same file as the certificate |
| `ssl_password_file` | Passwords for protected keys, one on each line. Each is tried in order |
| `ssl_client_certificate` | CAs whose client certificates are accepted, with `ssl_verify_client` |
| `ssl_trusted_certificate` | More CAs for the same check. **Never sent to browsers** |

For connections to servers behind the proxy there are `proxy_ssl_certificate`, `proxy_ssl_certificate_key`, `proxy_ssl_password_file` and `proxy_ssl_trusted_certificate`. The other proxy modules have the same with their own prefix.

## Adding the chain of the CA

Many CAs send the chain (`ca-bundle.crt`, `chain.pem`) as a file of its own. Put it behind the certificate, as for nginx:

```bash
cat www.crt ca-bundle.crt > www.pem
```

```powershell
Get-Content www.crt, ca-bundle.crt | Set-Content -Encoding ascii www.pem
```

A file that is called `fullchain.pem` has both already. Without the chain some browsers and most other programs do not trust the server. Putting the chain only into `ssl_trusted_certificate` does not help, here or in nginx.

## Forms of keys

RSA from 2048 bits and ECDSA, as `PRIVATE KEY`, `RSA PRIVATE KEY` or `EC PRIVATE KEY`. With a password: `ENCRYPTED PRIVATE KEY`, and the older form with `Proc-Type: 4,ENCRYPTED` and AES or 3DES.

A `.pfx` file must be converted first:

```bash
openssl pkcs12 -in www.pfx -nokeys -out www.pem
openssl pkcs12 -in www.pfx -nocerts -noenc -out www.key
```

Check that the certificate of the server comes first in `www.pem`.

## Who must be able to read the key

nginx reads keys as root and then gives up its rights. NETWebServer never runs as root: **the account of the service must be able to read the key** (`netwebserver` on Linux, `NT SERVICE\NETWebServer` on Windows), and nobody else should.

```bash
sudo install -o root -g netwebserver -m 0640 www.key /etc/netwebserver/certs/www.key
```

A key or password file that every account can read is refused. On Windows, a file that all signed-in users can read gives a warning.

### Let's Encrypt with certbot

Only root can open `/etc/letsencrypt`. Save this as `/etc/letsencrypt/renewal-hooks/deploy/netwebserver.sh` and make it executable. certbot runs it after each renewal:

```bash
#!/bin/bash
set -e
to=/etc/netwebserver/certs/$(basename "$RENEWED_LINEAGE")
install -d -o root -g netwebserver -m 0750 /etc/netwebserver/certs "$to"
install -o root -g netwebserver -m 0640 "$RENEWED_LINEAGE/fullchain.pem" "$RENEWED_LINEAGE/privkey.pem" "$to"
systemctl reload netwebserver
```

For a certificate that exists already, run it once with `RENEWED_LINEAGE=/etc/letsencrypt/live/www.example.com` in front.

## Changing certificates

Replace the files and reload. `netwebserver -t` checks them first. If a file is missing, broken or does not match its key, the reload fails and the old certificate stays in use.

**On Windows**, if you only add or change the chain of a certificate that is in use, restart the server. Windows keeps the first chain until then, and the error log says so. A renewed certificate needs only a reload.

## Differences from nginx

- One certificate for each `server`. nginx can have an RSA and an ECDSA one together.
- No variables in file names, and no `data:`, `engine:` or `store:`.
- A root certificate in the file is not sent. Browsers have it already.
- A protected key without `ssl_password_file` is an error. nginx asks for the password on the console.
- `ssl_stapling`, `ssl_crl`, `ssl_ciphers` and `ssl_session_cache` do not exist yet.
- Ed25519 keys are not supported, nor are keys protected with scrypt (`openssl pkcs8 -scrypt`, which is not the default).
- A key that every account can read is refused. nginx uses it without a word.
- A key of another kind than the certificate is refused. nginx starts with it, and then every connection fails.
