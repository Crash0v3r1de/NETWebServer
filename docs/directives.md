# All directives

Every directive that NETWebServer knows. A test compares this list with the program, so it is complete. The syntax is explained in [configuration](configuration.md), and what differs from nginx in [migrating from nginx](migrating-from-nginx.md).

- **Where** says which blocks a directive may be in. `main` is outside every block. In a `stream` block, `stream server` is a `server` inside `stream`.
- Unless noted, an inner block takes over what the outer one says, and its own line replaces that.
- A directive that is not in this list is an error. Nothing is skipped silently.
- **Extension** means that nginx does not have it, or only in its commercial version.

## Program

| Directive | Where | Default | Meaning |
|---|---|---|---|
| `error_log FILE [LEVEL]` | main | `logs/error.log error` | Also `stderr` and `syslog:`. May be repeated. Levels: `debug`, `info`, `notice`, `warn`, `error`, `crit`, `alert`, `emerg`. See [logs](logging.md) |
| `audit_log FILE` | main | `logs/audit.log` | Starts, reloads and commands. `off` for none. Extension |
| `log_rotate [size=SIZE] [daily] [keep=N] [gzip]` | main | off | Rotates every log file. `size` from 64k; `keep` is 10 unless set. Extension |
| `pid FILE` | main | none | Writes the number of the process to a file |
| `control_socket PATH` | main | `run/control.sock` | Where `netwebserver -s` reaches the server. `off` for none. Extension |
| `memory_budget SIZE` | main | half of the memory | What buffers, zones and caches may use together; at least 16m. When it runs short, new connections are refused. Extension |
| `worker_shutdown_timeout TIME` | main | 30s | How long requests may take to finish when the server stops |
| `events { }` | main | | Only for files that come from nginx |
| `worker_connections N` | main, events | 10000 | Client connections of the whole server |
| `php_mode MODE` | main | `standalone` | `standalone`, `managed` or `development`. See [PHP](php.md). Extension |
| `php_pool NAME { }` | main | | PHP for one site. Extension |
| `http { }` | main | | The web server |
| `stream { }` | main | | The [TCP proxy](tcp-proxy.md) |

## Servers and locations

| Directive | Where | Default | Meaning |
|---|---|---|---|
| `server { }` | http | | One site. Several can share an address |
| `listen ADDRESS [ssl] [quic] [default_server] [proxy_protocol] [backlog=N]` | server | | `80`, `*:80`, `127.0.0.1:80` or `[::]:80`. See [HTTP/3](http3.md) for `quic` |
| `server_name NAME...` | server | | `example.com`, `*.example.com`, `www.example.*`, or `~` and a regular expression |
| `location [=\|^~\|~\|~*] PATH { }` | server, location | | Rules for some addresses. `@name` for a named one. See [which location is used](configuration.md#which-location-is-used) |
| `internal` | location | | Only the server itself can go there |
| `error_page STATUS... [=[STATUS]] PAGE` | http, server, location | | A page, a named location or an address for an error |
| `return STATUS [TEXT]` | server, location, if | | Answers at once. With 301, 302, 303, 307 and 308 the text is an address. 444 closes the connection without an answer |
| `rewrite REGEX TARGET [last\|break\|redirect\|permanent]` | server, location, if | | Changes the path |
| `set $NAME VALUE` | server, location, if | | Sets a variable |
| `break` | server, location, if | | Leaves out the rewriting that follows |
| `if (CONDITION) { }` | server, location | | May contain only `return`, `rewrite`, `set` and `break` |
| `map SOURCE $NAME { }` | http, stream | | A variable whose value depends on another |
| `geo [$ADDRESS] $NAME { }` | http | | A variable whose value depends on an address |
| `split_clients SOURCE $NAME { }` | http | | A variable that divides clients by percentage |

## Connections and requests

| Directive | Where | Default | Meaning |
|---|---|---|---|
| `connections_per_client N` | http, stream | 256 | Connections from one address. `0` for no limit. Extension |
| `client_header_timeout TIME` | http, server | 15s | For the whole head of a request |
| `client_body_timeout TIME` | http, server, location | 30s | Between two parts of the body |
| `client_max_body_size SIZE` | http, server, location | 1m | Larger bodies get 413. `0` for no limit |
| `client_body_temp_path FOLDER` | http, server, location | `temp/client_body` | For bodies that are saved before they are sent on |
| `send_timeout TIME` | http, server, location | 30s | While the client reads nothing |
| `keepalive_timeout TIME` | http, server | 75s | How long an idle connection stays open |
| `keepalive_requests N` | http, server | 1000 | Requests of one connection |
| `large_client_header_buffers N SIZE` | http, server | 32k in total | The product is the largest head of a request |
| `max_headers N` | http, server | 100 | Header lines of a request |
| `underscores_in_headers on\|off` | http, server | off | Whether headers such as `X_Name` are passed on |
| `http2 on\|off` | http, server | off | See [HTTP/2](http2.md) |
| `http2_max_concurrent_streams N` | http, server | 128 | |
| `http3 on\|off` | http, server | on | Takes effect with `listen ... quic` |
| `http3_max_concurrent_streams N` | http, server | 128 | |
| `http3_advertise on\|off` | http, server | on | Sends `Alt-Svc`. Extension |
| `set_real_ip_from NETWORK` | http, server, stream, stream server | none | A load balancer in front that may say who the client is |
| `real_ip_header NAME` | http, server | `X-Real-IP` | The header it uses, or `proxy_protocol` |
| `real_ip_recursive on\|off` | http, server | off | Skips every trusted address in the header |

## TLS

[Certificates and keys](certificates.md) explains these.

| Directive | Where | Default | Meaning |
|---|---|---|---|
| `ssl_certificate FILE` | http, server, stream, stream server | | PEM: the certificate, then the chain |
| `ssl_certificate_key FILE` | http, server, stream, stream server | | PEM. Refused if every account can read it |
| `ssl_password_file FILE` | http, server, stream, stream server | | Passwords for protected keys |
| `ssl_protocols VERSION...` | http, server, stream, stream server | TLSv1.2 TLSv1.3 | Older versions are refused. Windows 10 and Server 2019 have no TLS 1.3 |
| `ssl_session_tickets on\|off` | http, server, stream, stream server | on | Whether clients can resume sessions |
| `ssl_reject_handshake on\|off` | http, server, stream, stream server | off | Refuses clients that ask for an unknown name |
| `ssl_verify_client on\|off\|optional\|optional_no_ca` | http, server, stream, stream server | off | Asks for a client certificate |
| `ssl_client_certificate FILE` | http, server, stream, stream server | | CAs for client certificates |
| `ssl_trusted_certificate FILE` | http, server, stream, stream server | | More CAs for the same check |
| `ssl_verify_depth N` | http, server, stream, stream server | 1 | Intermediate certificates of a client |
| `ssl_prefer_server_ciphers on\|off` | http, server, stream, stream server | off | Accepted; changes nothing |

## Files

| Directive | Where | Default | Meaning |
|---|---|---|---|
| `root FOLDER` | http, server, location | `html` | The path of the request is added to it |
| `alias FOLDER` | location | | Replaces the path of the location |
| `index NAME...` | http, server, location | `index.html` | The file for a folder |
| `try_files PATH... LAST` | server, location | | The first that exists. `LAST` is a path, a `@name` or `=STATUS` |
| `types { }` | http, server, location | built in | Media types by ending. The usual ones need no file |
| `default_type TYPE` | http, server, location | `text/plain` | For unknown endings |
| `charset NAME` | http, server, location | off | Added to the type of texts |
| `autoindex on\|off` | http, server, location | off | Lists folders without an index file |
| `autoindex_format html\|json` | http, server, location | html | |
| `autoindex_exact_size on\|off` | http, server, location | on | |
| `serve_dotfiles on\|off` | http, server, location | off | Files such as `.git` and `.env`. `/.well-known` always works. Extension |
| `disable_symlinks on\|off\|outside` | http, server, location | `outside` | `outside` refuses links that leave `root`, `on` all of them |
| `open_file_cache max=N [inactive=TIME]` | http, server, location | off | Remembers opened files. Much faster on Windows |
| `open_file_cache_valid TIME` | http, server, location | 60s | When a remembered file is checked again |
| `open_file_cache_errors on\|off` | http, server, location | off | Also remembers that a file is missing |

## Responses

| Directive | Where | Default | Meaning |
|---|---|---|---|
| `add_header NAME VALUE [always]` | http, server, location | | Without `always` only for successful answers and redirects |
| `add_header_inherit on\|off\|merge` | http, server, location | on | `merge` keeps the headers of the outer block. Otherwise one line here replaces all of them |
| `expires [modified] TIME` | http, server, location | off | `Expires` and `Cache-Control`. Also `epoch`, `max`, `off`, `-1` and `@15h30m` |
| `server_tokens on\|off\|none` | http, server, location | off | `on` shows the version, `none` sends no `Server` header |
| `gzip on\|off` | http, server, location | off | |
| `gzip_comp_level N` | http, server, location | 1 | 1 to 9 |
| `gzip_types TYPE...` | http, server, location | `text/html` | For gzip and brotli. `text/html` is always included, `*` means all |
| `gzip_min_length SIZE` | http, server, location | 256 | For gzip and brotli |
| `gzip_static on\|off` | http, server, location | off | Sends `file.gz` if it exists |
| `brotli on\|off` | http, server, location | off | Chosen before gzip. Extension |
| `brotli_comp_level N` | http, server, location | 4 | 0 to 11. Extension |
| `brotli_static on\|off` | http, server, location | off | Sends `file.br` if it exists. Extension |

## Access and limits

The part from `auth_basic` on is explained in [API gateway](api-gateway.md).

| Directive | Where | Default | Meaning |
|---|---|---|---|
| `allow ADDRESS` | http, server, location, stream, stream server | | An address, a network or `all`. The first line that matches decides |
| `deny ADDRESS` | http, server, location, stream, stream server | | |
| `satisfy all\|any` | http, server, location | all | Whether every check must agree, or one is enough |
| `limit_req_zone KEY zone=NAME:SIZE rate=RATE` | http | | `10r/s` or `30r/m` |
| `limit_req zone=NAME [burst=N] [nodelay\|delay=N]` | http, server, location | | May be repeated |
| `limit_req_status N` | http, server, location | 503 | |
| `limit_req_log_level LEVEL` | http, server, location | error | |
| `limit_req_dry_run on\|off` | http, server, location | off | Counts and logs, but refuses nothing |
| `limit_conn_zone KEY zone=NAME:SIZE` | http, stream | | |
| `limit_conn NAME N` | http, server, location, stream, stream server | | Requests in progress, or TCP sessions |
| `limit_conn_status N` | http, server, location | 503 | |
| `limit_conn_log_level LEVEL` | http, server, location | error | |
| `limit_conn_dry_run on\|off` | http, server, location | off | |
| `quota_zone KEY zone=NAME:SIZE period=PERIOD` | http | | `minute`, `hour`, `day` or `month`. Extension |
| `quota zone=NAME limit=N` | http, server, location | | Extension |
| `quota_status N` | http, server, location | 429 | Extension |
| `quota_headers on\|off` | http, server, location | on | Extension |
| `auth_basic AREA` | http, server, location | off | Name and password |
| `auth_basic_user_file FILE` | http, server, location | | |
| `auth_api_key AREA [key=VALUE]` | http, server, location | off | Extension |
| `auth_api_key_file FILE` | http, server, location | | Extension |
| `auth_request PATH` | http, server, location | off | Another server decides |
| `auth_request_set $NAME VALUE` | http, server, location | | |
| `auth_jwt AREA [token=VALUE]` | http, server, location | off | Signed tokens. Extension |
| `auth_jwt_key_file FILE` | http, server, location | | Extension |
| `auth_jwt_key_request PATH` | http, server, location | | Extension |
| `auth_jwt_key_cache TIME` | http, server, location | 10m | Extension |
| `auth_jwt_algorithms NAME...` | http, server, location | those with a public key | Extension |
| `auth_jwt_issuer NAME...` | http, server, location | any | Extension |
| `auth_jwt_audience NAME...` | http, server, location | any | Extension |
| `auth_jwt_leeway TIME` | http, server, location | 0s | Extension |
| `auth_jwt_require_expiry on\|off` | http, server, location | on | Extension |
| `auth_jwt_require VALUE... [error=401\|403]` | http, server, location | | Extension |
| `auth_jwt_claim_set $NAME CLAIM...` | http | | Extension |
| `auth_jwt_header_set $NAME FIELD...` | http | | Extension |
| `cors_allow_origin ORIGIN...` | http, server, location | off | Extension, like the others that begin with `cors_` |
| `cors_allow_methods METHOD...` | http, server, location | GET HEAD POST | |
| `cors_allow_headers NAME...` | http, server, location | none | |
| `cors_expose_headers NAME...` | http, server, location | none | |
| `cors_allow_credentials on\|off` | http, server, location | off | |
| `cors_max_age TIME` | http, server, location | 10m | |

## Logs, metrics and copies

| Directive | Where | Default | Meaning |
|---|---|---|---|
| `log_format NAME [escape=default\|json] TEXT...` | http, stream | `combined` | See [logs](logging.md) |
| `access_log FILE [FORMAT] [overflow=drop\|wait] [if=VALUE]` | http, server, location, stream, stream server | `logs/access.log combined`; in `stream` `logs/stream.log` | `off` for none |
| `metrics [remote]` | location | | See [monitoring](monitoring.md). Extension |
| `mirror PATH` | http, server, location | off | Sends a copy of each request |
| `mirror_request_body on\|off` | http, server, location | on | |
| `mirror_max_body_size SIZE` | http, server, location | 64k | Extension |
| `mirror_max_requests N` | http, server, location | 100 | Extension |

## Passing requests on

The directives of the different protocols have the same endings. `_connect_timeout` in the table therefore stands for `proxy_connect_timeout`, `grpc_connect_timeout` and so on, for each protocol in the second column.

| Ending | Protocols | Where | Default | Meaning |
|---|---|---|---|---|
| `_pass ADDRESS` | proxy, grpc, fastcgi, uwsgi, scgi, memcached | location | | A server, or the name of an `upstream` |
| `_connect_timeout TIME` | proxy, grpc, fastcgi, uwsgi, scgi, memcached | http, server, location | 5s | |
| `_send_timeout TIME` | proxy, grpc, fastcgi, uwsgi, scgi, memcached | http, server, location | 60s | |
| `_read_timeout TIME` | proxy, grpc, fastcgi, uwsgi, scgi, memcached | http, server, location | 60s | While the server sends nothing |
| `_buffer_size SIZE` | proxy, grpc, fastcgi, uwsgi, scgi, memcached | http, server, location | 16k | The largest head of a response, at most 32k |
| `_next_upstream CONDITION...` | proxy, grpc, fastcgi, uwsgi, scgi, memcached | http, server, location | error timeout | When another server is tried. Also `invalid_header`, `http_500` to `http_504`, `http_403`, `http_404`, `http_429`, `non_idempotent`, `off` |
| `_next_upstream_tries N` | proxy, grpc, fastcgi, uwsgi, scgi, memcached | http, server, location | 0 | `0` for all servers |
| `_next_upstream_timeout TIME` | proxy, grpc, fastcgi, uwsgi, scgi, memcached | http, server, location | 0 | `0` for no limit |
| `_ignore_client_abort on\|off` | proxy, grpc, fastcgi, uwsgi, scgi, memcached | http, server, location | off | Lets the server finish when the client is gone |
| `_set_header NAME VALUE` | proxy, grpc | http, server, location | | One line replaces all of the outer block |
| `_param NAME VALUE [if_not_empty]` | fastcgi, uwsgi, scgi | http, server, location | the usual ones | |
| `_hide_header NAME` | proxy, grpc, fastcgi, uwsgi, scgi | http, server, location | | |
| `_pass_header NAME` | proxy, grpc, fastcgi, uwsgi, scgi | http, server, location | | |
| `_ignore_headers NAME...` | proxy, grpc, fastcgi, uwsgi, scgi | http, server, location | | |
| `_intercept_errors on\|off` | proxy, grpc, fastcgi, uwsgi, scgi | http, server, location | off | Uses `error_page` for errors of the server behind |
| `_pass_request_headers on\|off` | proxy, fastcgi, uwsgi, scgi | http, server, location | on | |
| `_pass_request_body on\|off` | proxy, fastcgi, uwsgi, scgi | http, server, location | on | |
| `_buffering on\|off` | proxy, fastcgi, uwsgi, scgi | http, server, location | off for `proxy`, otherwise on | Reads ahead of a slow client |
| `_buffers N SIZE` | proxy, fastcgi, uwsgi, scgi | http, server, location | 8 16k | How far ahead. Only in memory |
| `_request_buffering on\|off` | proxy, fastcgi, uwsgi, scgi | http, server, location | off for `proxy`, otherwise on | Saves the body before it is sent on |
| `_ssl_certificate FILE` | proxy, grpc, uwsgi | http, server, location | | Our certificate, for servers that ask for one |
| `_ssl_certificate_key FILE` | proxy, grpc, uwsgi | http, server, location | | |
| `_ssl_password_file FILE` | proxy, grpc, uwsgi | http, server, location | | |
| `_ssl_trusted_certificate FILE` | proxy, grpc, uwsgi | http, server, location | those of the system | CAs for the server behind |
| `_ssl_verify on\|off` | proxy, grpc, uwsgi | http, server, location | **on** | |
| `_ssl_verify_depth N` | proxy, grpc, uwsgi | http, server, location | 5 | |
| `_ssl_name NAME` | proxy, grpc, uwsgi | http, server, location | the host in the address | The name in the certificate |
| `_ssl_server_name on` | proxy, grpc, uwsgi | http, server, location | on | Always on |
| `_ssl_protocols VERSION...` | proxy, grpc, uwsgi | http, server, location | TLSv1.2 TLSv1.3 | |
| `_ssl_session_reuse on\|off` | proxy, grpc, uwsgi | http, server, location | on | |

Only for one protocol:

| Directive | Where | Default | Meaning |
|---|---|---|---|
| `proxy_http_version 1.1\|2` | http, server, location | 1.1 | |
| `proxy_method METHOD` | http, server, location | that of the client | |
| `proxy_set_body TEXT` | http, server, location | that of the client | |
| `proxy_redirect default\|off\|FROM TO` | http, server, location | default | Changes `Location` in answers |
| `fastcgi_index NAME` | http, server, location | none | Added to an address that ends with a slash |
| `fastcgi_split_path_info REGEX` | location | | Two groups: the script and the rest |
| `fastcgi_script_check on\|off` | http, server, location | on | See [which scripts run](application-backends.md#which-scripts-run). Extension |
| `fastcgi_script_extensions ENDING...` | http, server, location | `.php` | Extension |
| `php_deny FOLDER...` | http, server, location | | Folders in which no script runs. Extension |
| `fastcgi_keep_conn off` | http, server, location | off | `on` is refused |
| `uwsgi_modifier1 N` | http, server, location | 0 | |
| `uwsgi_modifier2 N` | http, server, location | 0 | |
| `memcached_gzip_flag N` | http, server, location | 0 | |
| `resolver ADDRESS... [valid=TIME] [ipv4=on\|off] [ipv6=on\|off]` | http, server, location, upstream, stream, stream server, stream upstream | that of the system | DNS servers, for names in variables and for `resolve` |
| `resolver_timeout TIME` | http, server, location, upstream, stream, stream server, stream upstream | 30s | |

## Caching

For `proxy`, `fastcgi`, `uwsgi` and `scgi`. [Caching](caching.md) explains them.

| Ending | Protocols | Where | Default | Meaning |
|---|---|---|---|---|
| `_cache_path FOLDER keys_zone=NAME:SIZE ...` | proxy, fastcgi, uwsgi, scgi | http | | |
| `_cache NAME` | proxy, fastcgi, uwsgi, scgi | http, server, location | off | |
| `_cache_key TEXT` | proxy, fastcgi, uwsgi, scgi | http, server, location | [see there](caching.md#the-key) | |
| `_cache_valid [STATUS...] TIME` | proxy, fastcgi, uwsgi, scgi | http, server, location | | |
| `_cache_methods GET HEAD` | proxy, fastcgi, uwsgi, scgi | http, server, location | GET HEAD | |
| `_cache_min_uses N` | proxy, fastcgi, uwsgi, scgi | http, server, location | 1 | |
| `_cache_use_stale CONDITION...` | proxy, fastcgi, uwsgi, scgi | http, server, location | off | |
| `_cache_background_update on\|off` | proxy, fastcgi, uwsgi, scgi | http, server, location | off | |
| `_cache_revalidate on\|off` | proxy, fastcgi, uwsgi, scgi | http, server, location | **on** | |
| `_cache_lock on\|off` | proxy, fastcgi, uwsgi, scgi | http, server, location | **on** | |
| `_cache_lock_timeout TIME` | proxy, fastcgi, uwsgi, scgi | http, server, location | 5s | |
| `_cache_lock_age TIME` | proxy, fastcgi, uwsgi, scgi | http, server, location | 5s | |
| `_cache_bypass VALUE...` | proxy, fastcgi, uwsgi, scgi | http, server, location | | |
| `_no_cache VALUE...` | proxy, fastcgi, uwsgi, scgi | http, server, location | | |
| `_cache_convert_head on\|off` | proxy | http, server, location | on | |

## Groups of servers

[Load balancing](load-balancing.md) explains them.

| Directive | Where | Default | Meaning |
|---|---|---|---|
| `upstream NAME { }` | http, stream | | |
| `server ADDRESS [PARAMETER...]` | upstream, stream upstream | | `weight=`, `max_conns=`, `max_fails=`, `fail_timeout=`, `slow_start=`, `backup`, `down`, `drain`, `resolve` |
| `least_conn` | upstream, stream upstream | | Fewest requests in progress |
| `random [two [METHOD]]` | upstream, stream upstream | | |
| `hash KEY [consistent]` | upstream, stream upstream | | |
| `ip_hash` | upstream | | |
| `least_time header\|last_byte` | upstream | | Extension |
| `sticky cookie NAME [PARAMETER...]` | upstream | | Extension |
| `queue N [timeout=TIME]` | upstream | off | Requests that wait for `max_conns`. Extension |
| `keepalive N` | upstream | 32 | Idle connections that stay open for each server |
| `keepalive_requests N` | upstream | 1000 | |
| `keepalive_time TIME` | upstream | 1h | |
| `keepalive_timeout TIME` | upstream | 60s | |
| `health_check [PARAMETER...]` | upstream, stream upstream | off | Extension |
| `circuit_breaker [PARAMETER...]` | upstream, stream upstream | off | Extension |
| `retry_budget N% [min=N]` | upstream | 20% min=100 | Extension |
| `zone NAME [SIZE]` | upstream, stream upstream | | Accepted; not needed |
| `match NAME { }` | http | | A good answer to a health check. Extension |
| `status [!] STATUS...` | match | 200-399 | |
| `header NAME [OPERATOR VALUE]` | match | | |
| `body ~\|!~ REGEX` | match | | |

## PHP pools

[PHP](php.md) explains them. All of them are extensions.

| Directive | Where | Default | Meaning |
|---|---|---|---|
| `mode MODE` | php_pool | `php_mode` | For this pool only |
| `server ADDRESS` | php_pool | | A PHP that somebody else runs |
| `binary FILE` | php_pool | the usual places | |
| `ini FILE` | php_pool | that of PHP | |
| `php_value NAME VALUE` | php_pool | | |
| `workers N` | php_pool | 2 for each processor, 4 to 32 | |
| `max_requests N` | php_pool | 500 | |
| `memory_limit SIZE` | php_pool | 256m | |
| `queue N [timeout=TIME]` | php_pool | 200 timeout=30s | |
| `account NAME` | php_pool | set by the script | |
| `data FOLDER` | php_pool | `php/NAME` | |
| `sockets FOLDER` | php_pool | `/run/netwebserver-php/NAME` | Linux only |

## TCP proxy

Those that only a `stream` block has, or that mean something else there. [TCP proxy](tcp-proxy.md) explains them.

| Directive | Where | Default | Meaning |
|---|---|---|---|
| `server { }` | stream | | |
| `listen ADDRESS [ssl] [proxy_protocol] [backlog=N]` | stream server | | |
| `proxy_pass ADDRESS` | stream server | | |
| `proxy_connect_timeout TIME` | stream, stream server | 5s | |
| `proxy_timeout TIME` | stream, stream server | 10m | |
| `proxy_half_close on\|off` | stream, stream server | off | |
| `proxy_next_upstream on\|off` | stream, stream server | on | |
| `proxy_next_upstream_tries N` | stream, stream server | 0 | |
| `proxy_next_upstream_timeout TIME` | stream, stream server | 0 | |
| `proxy_protocol on\|off` | stream, stream server | off | |
| `proxy_protocol_timeout TIME` | stream, stream server | 15s | |
| `proxy_ssl on\|off` | stream, stream server | off | |
| `proxy_ssl_certificate FILE` | stream, stream server | | |
| `proxy_ssl_certificate_key FILE` | stream, stream server | | |
| `proxy_ssl_password_file FILE` | stream, stream server | | |
| `proxy_ssl_trusted_certificate FILE` | stream, stream server | those of the system | |
| `proxy_ssl_verify on\|off` | stream, stream server | **on** | |
| `proxy_ssl_verify_depth N` | stream, stream server | 5 | |
| `proxy_ssl_name NAME` | stream, stream server | the host in the address | |
| `proxy_ssl_server_name on` | stream, stream server | on | |
| `proxy_ssl_protocols VERSION...` | stream, stream server | TLSv1.2 TLSv1.3 | |
| `proxy_ssl_session_reuse on\|off` | stream, stream server | on | |
| `ssl_handshake_timeout TIME` | stream, stream server | 15s | |
| `ssl_preread on\|off` | stream, stream server | off | |
| `preread_timeout TIME` | stream, stream server | 30s | |
| `ssl_alpn NAME...` | stream, stream server | none | |

## Accepted, but not needed

These tune something in nginx that the server does by itself here. They are accepted so that existing files work, and `netwebserver -t` warns that they change nothing.

| Directive | Where |
|---|---|
| `worker_processes` | main |
| `worker_cpu_affinity` | main |
| `pcre_jit` | main |
| `use` | events |
| `multi_accept` | events |
| `accept_mutex` | events |
| `sendfile` | http, server, location |
| `sendfile_max_chunk` | http, server, location |
| `tcp_nopush` | http, server, location |
| `tcp_nodelay` | http, server, location, stream, stream server |
| `types_hash_max_size` | http, server, location |
| `types_hash_bucket_size` | http, server, location |
| `server_names_hash_max_size` | http |
| `server_names_hash_bucket_size` | http |
| `variables_hash_max_size` | http |
| `variables_hash_bucket_size` | http |

## Refused with an explanation

| Directive | Where | Instead |
|---|---|---|
| `user` | main | The server never changes its account. Choose the account of the service, as the installer does |
