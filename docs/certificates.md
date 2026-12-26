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

## Permissions of the key

**NETWebServer refuses a private key or password file that every account on the computer can read.** It does not start with such a file, `netwebserver -t` fails, and a reload keeps the old configuration:

```
every account on this computer can read the private key "..."; let only the server and administrators read it
```

Any program and any user could copy such a key and pretend to be your site. nginx uses the key without a word, so files that worked there may have to be changed first. This cannot be turned off.

| | Refused if one of these can read it |
|---|---|
| Linux | Others (the last digit of the mode, as in `0644`) |
| Windows | `Everyone`, `Users`, `Authenticated Users`, `INTERACTIVE`, `Guests`, `Domain Users` and similar groups. New files in many folders have this |

The account of the service must be able to read the key: `netwebserver` on Linux, `NT SERVICE\NETWebServer` on Windows. nginx starts as root and reads keys that only root can read, but NETWebServer never runs as root. The certificate is public, so its permissions do not matter as long as the service can read it.

### Linux

```bash
# The folder and the files belong to root. The server may read them, others may not.
sudo install -d -o root -g netwebserver -m 0750 /etc/netwebserver/certs
sudo install -o root -g netwebserver -m 0640 www.pem www.key /etc/netwebserver/certs/

# Check: "root netwebserver 640", and then the configuration as the server sees it
sudo stat -c '%U %G %a' /etc/netwebserver/certs/www.key
sudo -u netwebserver /usr/local/lib/netwebserver/netwebserver -t -p /var/lib/netwebserver -c /etc/netwebserver/netwebserver.conf

sudo systemctl reload netwebserver
```

For files that are there already:

```bash
sudo chown root:netwebserver /etc/netwebserver/certs/www.key
sudo chmod 0640 /etc/netwebserver/certs/www.key
```

After installation from a `.deb` or `.rpm` package the program is `/usr/libexec/netwebserver/netwebserver`.

### Windows

In PowerShell as administrator:

```powershell
$certs = 'C:\ProgramData\NETWebServer\conf\certs'
New-Item -ItemType Directory -Force $certs | Out-Null
Copy-Item www.pem, www.key $certs

# Only SYSTEM (S-1-5-18), administrators (S-1-5-32-544) and the server. The numbers work in every language of Windows.
icacls $certs /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' 'NT SERVICE\NETWebServer:(OI)(CI)RX'
# The files get exactly these permissions, whatever they had before.
icacls "$certs\*" /reset
icacls $certs /setowner '*S-1-5-32-544' /T

# Check: three lines, without Users, Everyone or Authenticated Users
icacls "$certs\www.key"
& 'C:\Program Files\NETWebServer\netwebserver.exe' -t -p C:\ProgramData\NETWebServer

& 'C:\Program Files\NETWebServer\netwebserver.exe' -s reload -p C:\ProgramData\NETWebServer
```

Use `/reset` also after moving a file there: a moved file keeps its old permissions, a copied one does not. Delete the copies of the key that are left elsewhere.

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

## Ciphers

**On Linux, the client's order decides,** as in nginx. Phones and small computers without instructions for AES ask for ChaCha20, which is several times as fast for them and needs TLS 1.3 here. The server offers only ciphers with forward secrecy. A client that lists an old CBC cipher before a better one gets the server's order instead. `ssl_prefer_server_ciphers` is accepted; `on` gives a warning and changes nothing.

**HTTP/3** is different: MsQuic decides there, and prefers AES-256.

## Old ciphers on Windows

Windows chooses the ciphers for all programs together, so `ssl_ciphers` cannot do it here. With an RSA certificate, Server 2019 and 2022 still offer old ones for TLS 1.2: `TLS_RSA_*` has no forward secrecy (who steals the key later can read recorded traffic), and `*_CBC_*` is out of date. Current browsers do not need them. On Linux the server does not offer `TLS_RSA_*` at all.

An ECDSA certificate avoids the `TLS_RSA_*` ones. To turn off both kinds, in PowerShell as administrator:

```powershell
foreach ($name in (Get-TlsCipherSuite).Name) {
    if ($name -like 'TLS_RSA_*' -or $name -like '*_CBC_*') { Disable-TlsCipherSuite -Name $name }
}
Restart-Service NETWebServer
```

**This is a setting of the whole computer.** Other programs on it, and very old clients, may stop working. `Enable-TlsCipherSuite -Name NAME` takes it back.

## Differences from nginx

- One certificate for each `server`. nginx can have an RSA and an ECDSA one together.
- No variables in file names, and no `data:`, `engine:` or `store:`.
- A root certificate in the file is not sent. Browsers have it already.
- A protected key without `ssl_password_file` is an error. nginx asks for the password on the console.
- `ssl_stapling`, `ssl_crl`, `ssl_ciphers` and `ssl_session_cache` do not exist yet.
- Ed25519 keys are not supported, nor are keys protected with scrypt (`openssl pkcs8 -scrypt`, which is not the default).
- A key that every account can read is refused, see [above](#permissions-of-the-key).
- A key of another kind than the certificate is refused. nginx starts with it, and then every connection fails.
