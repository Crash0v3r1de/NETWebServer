# Migrating from nginx

The configuration files have the same syntax, and most directives have the same names and meanings. This page lists what to do, what behaves differently and what is missing.

## In five steps

1. Copy the files of nginx to a folder of their own, for example `~/try/conf`, and rename `nginx.conf` to `netwebserver.conf`.
2. Run `netwebserver -t -p ~/try`. Each run shows mistakes with file, line and column.
3. Fix them with the lists below. Usually this means removing `user`, `ssl_ciphers`, `ssl_session_cache` and `ssl_stapling`.
4. Let it listen on other ports next to nginx, and compare the answers for the addresses that matter.
5. Stop nginx, change the ports and reload.

Lines that only tune nginx, such as `worker_processes` and `sendfile`, can stay. The check warns that they do nothing.

## Different on purpose

### Safer defaults

| | nginx | Here |
|---|---|---|
| Certificate of servers behind the proxy (`proxy_ssl_verify`) | not checked | **checked** |
| Files that begin with a dot | sent | 404, except `/.well-known`. `serve_dotfiles on;` |
| Links that lead out of `root` | followed | refused. `disable_symlinks off;` |
| `X-Forwarded-*` | you add them | sent by itself; what the client claims is removed unless `set_real_ip_from` trusts it |
| Private key that everybody can read | used | refused |
| `server_tokens` | shows the version | off |
| `$remote_user` | what the client claims | empty until the check has succeeded |
| PHP | anything that the location sends | only existing files that end in `.php`, inside `root` |
| TLS 1.0 and 1.1 | possible | refused |
| Connections of one address | no limit | 256, `connections_per_client` |

### Other values

| Directive | nginx | Here |
|---|---|---|
| `proxy_connect_timeout` and its relatives | 60s | 5s |
| `client_header_timeout` | 60s | 15s |
| `client_body_timeout`, `send_timeout` | 60s | 30s |
| `proxy_buffering`, `proxy_request_buffering` | on | off |
| `proxy_cache_lock`, `proxy_cache_revalidate` | off | on |
| `gzip_min_length` | 20 | 256 |
| `$binary_remote_addr` with IPv6 | the address | its network (/64) |

### Other behaviour

- **One process with many threads,** not several workers. Limits and caches are therefore exact for the whole server.
- **`if` may contain only** `return`, `rewrite`, `set` and `break`.
- **A reload is all or nothing.** If a certificate or a log file is missing, nothing changes. `-s reload` waits and shows the result.
- **Limits by user run after authentication,** so they see the real name.
- **Regular expressions** are those of .NET. They are nearly the same as PCRE; write possessive quantifiers (`a++`) as atomic groups (`(?>a+)`). One that takes longer than 100 ms is stopped.
- **On Windows,** regular expressions in `location` ignore case.
- **Several ranges in one request** get the whole file.
- **Redirects** send the address as you wrote it. `return 301 /new;` sends `Location: /new`, without the name of the server.
- **Files and logs** start at the folder after `-p`, and certificates and included files at the folder of the configuration.

Each guide has its own list: [certificates](certificates.md#differences-from-nginx), [HTTP/3](http3.md#differences-from-nginx), [load balancing](load-balancing.md#differences-from-nginx), [caching](caching.md#differences-from-nginx), [PHP and other applications](application-backends.md#differences-from-nginx).

## Not here

These are errors, so that nobody relies on something that does not happen.

| nginx | What to do |
|---|---|
| `user` | Remove it. The service has its own account from the start |
| `daemon`, `master_process`, `env`, `lock_file`, `working_directory`, `load_module` | Remove them |
| `worker_rlimit_nofile`, `worker_priority` | `LimitNOFILE=`, `Nice=` in the systemd unit |
| `ssl_ciphers`, `ssl_conf_command`, `ssl_ecdh_curve`, `ssl_dhparam` | Remove them. See [ciphers](certificates.md#ciphers) |
| `ssl_session_cache`, `ssl_session_timeout`, `ssl_session_ticket_key` | Remove them. `ssl_session_tickets` works |
| `ssl_stapling`, `ssl_stapling_verify`, `ssl_ocsp`, `ssl_crl`, `ssl_early_data`, `ssl_buffer_size` | Remove them |
| `ssl on;` | `listen 443 ssl;` |
| `listen ... http2` | `http2 on;` |
| `gzip_vary`, `gzip_proxied`, `gzip_disable`, `gzip_buffers`, `gzip_http_version` | Remove them. `Vary` is always sent |
| `client_body_buffer_size`, `client_header_buffer_size`, `output_buffers`, `postpone_output`, `lingering_close`, `aio`, `directio`, `thread_pool` | Remove them |
| `proxy_temp_path`, `proxy_max_temp_file_size`, `proxy_busy_buffers_size`, `proxy_headers_hash_*` | Remove them. Responses are not saved on the disk |
| `proxy_cookie_domain`, `proxy_cookie_path`, `proxy_cookie_flags` | Set the cookie correctly in the application |
| `proxy_bind`, `proxy_store`, `proxy_limit_rate`, `proxy_ssl_ciphers`, `proxy_ssl_crl` | Not possible |
| `limit_rate`, `limit_rate_after` | Not possible |
| `limit_except` | `map $request_method` and `if ($refused) { return 405; }`, see below |
| `stub_status` | [`metrics`](monitoring.md) |
| `secure_link`, `valid_referers`, `userid`, `random_index` | Not possible |
| `sub_filter`, `ssi`, `xslt`, `image_filter`, `add_trailer`, `gunzip`, `slice` | Not possible |
| `dav_methods`, `mp4`, `flv`, `geoip`, `perl`, `js_import`, `mail` | Not possible |
| `etag`, `if_modified_since`, `max_ranges`, `chunked_transfer_encoding`, `keepalive_disable`, `merge_slashes`, `ignore_invalid_headers` | Remove them. The usual behaviour is built in |
| `absolute_redirect`, `port_in_redirect`, `server_name_in_redirect` | Remove them |
| `log_not_found`, `log_subrequest`, `rewrite_log`, `open_log_file_cache` | Remove them |
| `escape=none` in `log_format` | `escape=json`, or none of it |
| UDP in `stream` | Not yet |

Only some methods:

```nginx
http {
    map $request_method $refused {
        default 1;
        GET     0;
        HEAD    0;
        POST    0;
    }
    server {
        listen 80;
        if ($refused) { return 405; }
        root /srv/www;
    }
}
```

## New here

| | |
|---|---|
| Health checks, circuit breaker, queue, sticky sessions, `least_time` | [Load balancing](load-balancing.md) |
| Signed tokens, API keys, quotas, CORS | [API gateway](api-gateway.md) |
| Purging a cache by address, prefix or tag | [Caching](caching.md#deleting-stored-responses) |
| Brotli | [Directives](directives.md#responses) |
| Metrics for Prometheus | [Monitoring](monitoring.md) |
| Rotation of logs, and an audit log that shows changes | [Logs](logging.md) |
| PHP pools with an account for each site, also on Windows | [PHP](php.md) |
| `memory_budget` | [Directives](directives.md#program) |
