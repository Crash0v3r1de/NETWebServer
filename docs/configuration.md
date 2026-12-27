# Configuration

The configuration is a text file with the syntax of nginx. All directives are in [directives](directives.md), complete examples in [examples](examples.md).

```nginx
error_log logs/error.log warn;          # a directive: name, values, semicolon

http {                                  # a block
    server {
        listen 80;
        server_name example.com;

        location / {
            root sites/example;
        }
    }
}
```

After each change:

```bash
netwebserver -t           # is it valid?
netwebserver -s reload    # use it
```

An installed service needs `-p` and `-c` as well, see [command line](command-line.md).

## Syntax

- `#` begins a comment.
- A value with spaces, `;`, `{` or `}` needs quotes: `"..."` or `'...'`.
- **Paths on Windows:** write `C:/sites/example`. A single `\` can have another meaning.
- **Sizes:** `512`, `16k`, `10m`, `2g`.
- **Times:** `500ms`, `30s`, `5m`, `12h`, `7d`, `2w`, and together `1h30m`. A number alone means seconds.
- **An unknown directive is an error,** as is one in the wrong block or one that is given twice. The message has the file, line and column.
- A file can have 16 MB.

## Where paths start

| Path | Starts at |
|---|---|
| Included files, certificates, keys, files with users | The folder of the configuration file |
| Everything else, such as `root` and logs | The folder after `-p` |

`root html;` in the file `/opt/web/conf/netwebserver.conf` with `-p /opt/web` is therefore `/opt/web/html`, and `ssl_certificate site.pem;` is `/opt/web/conf/site.pem`. Absolute paths are never ambiguous.

## Several files

```nginx
http {
    include sites/*.conf;
}
```

A `*` is allowed in the name of the file, not in its folder. The files are read in the order of their names, and no file is fine too. A file that is named without a `*` must exist.

## Blocks

| Block | In | Contains |
|---|---|---|
| (none) | | The program: logs, memory, PHP pools |
| `http` | | Everything about HTTP |
| `server` | `http` | One site |
| `location` | `server`, `location` | Rules for some of its addresses |
| `upstream` | `http`, `stream` | A group of servers behind the proxy |
| `stream` | | The [TCP proxy](tcp-proxy.md) |

Inner blocks take over the settings of the outer ones and can replace them. **For lists, one line replaces all of the outer block:** a `location` with a single `add_header`, `proxy_set_header`, `allow` or `access_log` has none of those of its `server`. `add_header_inherit merge;` changes that for `add_header`.

## Which server is used

1. The address and port must match a `listen`.
2. Among those, `server_name` is compared with the name that the client asked for: first exact names, then `*.example.com` (the longest), then `www.example.*`, then regular expressions in the order of the file.
3. If none matches, the block with `default_server` is used, or the first one for this address.

Refuse unknown names, instead of showing them a site by accident:

```nginx
server {
    listen 80 default_server;
    return 444;                    # closes the connection
}
server {
    listen 443 ssl default_server;
    ssl_reject_handshake on;
}
```

## Which location is used

| Order | Form | Matches |
|---|---|---|
| 1 | `location = /exact` | Only this path |
| 2 | `location ^~ /images/` | Paths that begin with it. If it is the longest, no regular expressions are tried |
| 3 | `location ~ \.php$`, `~*` without regard to case | A regular expression. The first in the file wins |
| 4 | `location /docs/` | Paths that begin with it. The longest wins |

```nginx
location = /             { return 302 /start/; }     # only the first page
location /               { root sites/main; }        # everything else
location ^~ /downloads/  { root /srv; }              # also /downloads/x.php
location ~ \.php$        { return 404; }
```

On Windows, regular expressions ignore case, because the file system does too. Otherwise `/INDEX.PHP` would avoid a rule for `.php`.

A `location /app/` does not answer `/app`. Add `location = /app { return 301 /app/; }` if people will type it.

## `root` and `alias`

```nginx
location /pictures/ { root  /srv; }           # /pictures/a.png is /srv/pictures/a.png
location /photos/   { alias /srv/pictures/; } # /photos/a.png   is /srv/pictures/a.png
```

With `alias`, end both with a slash. Otherwise the check refuses it, because `/photos../` could reach the folder above.

## The address after `proxy_pass`

```nginx
location /one/ { proxy_pass http://127.0.0.1:8080; }        # /one/a arrives as /one/a
location /two/ { proxy_pass http://127.0.0.1:8080/; }       # /two/a arrives as /a
```

## `if`

`if` may contain only `return`, `rewrite`, `set` and `break`. What nginx also allows there often did something other than expected. Use `map` or another `location` instead:

```nginx
http {
    map $http_user_agent $refused {
        default    0;
        ~*badbot   1;
    }
    server {
        listen 80;
        if ($refused) { return 403; }
    }
}
```

## Mistakes that `-t` finds

- Directives that do not exist or stand in the wrong place.
- Certificates and keys that do not belong together, have ended, or that every account can read.
- Files with users, keys and tokens that have mistakes.
- Regular expressions that can take very long.
- Names that no `upstream` has.

It does not open ports and does not ask whether the servers behind the proxy answer.
