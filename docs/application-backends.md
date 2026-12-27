# PHP, Python and memcached

NETWebServer speaks FastCGI, uwsgi, SCGI and the memcached protocol. The directives are those of nginx: `fastcgi_*`, `uwsgi_*`, `scgi_*` and `memcached_*`. The parameter files that come with nginx (`fastcgi.conf`, `uwsgi_params`, `scgi_params`) work unchanged, but none of them is needed: the usual parameters are always sent, and a directive only changes or adds one.

## PHP

PHP always runs in its own process. NETWebServer can start and watch it, which `docs/php.md` explains and which works in the same way on Windows and Linux. This page is about PHP that something else runs, for example PHP-FPM:

```nginx
upstream php {
    server unix:/run/php/php8.3-fpm.sock max_conns=20;   # as many as PHP-FPM has processes
    queue 100 timeout=10s;                               # others wait here, and then get 502
}

server {
    listen 80;
    root  /var/www/site;
    index index.php;

    location /         { try_files $uri $uri/ /index.php$is_args$args; }
    location ~ \.php$  { fastcgi_pass php; }
}
```

This is all that WordPress and Laravel need. For Laravel, `root` is its `public` folder.

- **The account of the server needs access to the socket**, usually through the group in `listen.group`.
- **WordPress** uses readable addresses without `index.php` only if it recognises the web server: add `fastcgi_param SERVER_SOFTWARE nginx;`.
- **Behind another proxy,** name it with `set_real_ip_from`. Otherwise `X-Forwarded-*` headers do not reach PHP, because any client can send them.

### Which scripts run

Before PHP is asked, the server checks `SCRIPT_FILENAME` itself. The answer is 404 unless it is a regular file inside the document root whose name ends in `.php`, also after following links. A picture with code in it does not run, whatever the settings of PHP are.

| Directive | Meaning |
|---|---|
| `fastcgi_script_extensions .php .phtml;` | Other allowed endings |
| `php_deny uploads;` | Folders in the document root where no script runs, such as those with uploaded files |
| `fastcgi_script_check off;` | No check. Needed if PHP sees other paths than the server, for example in a container, or if the application is not PHP. Then `security.limit_extensions` of PHP-FPM is the only protection. |
| `fastcgi_split_path_info ^(.+?\.php)(/.*)$;` | For addresses such as `/index.php/news/5` |

## Python and others

```nginx
location /one/   { uwsgi_pass 127.0.0.1:3031; }        # uWSGI, or gunicorn --protocol uwsgi
location /two/   { scgi_pass  127.0.0.1:4000; }
location /three/ { proxy_pass http://127.0.0.1:8000; } # everything that speaks HTTP
```

- `suwsgi://host:port` uses TLS, with the `uwsgi_ssl_*` directives. The certificate is checked by default.
- uWSGI closes the connection if the parameters are larger than its `buffer-size`, which is 4096 by default. The error log says so when it is likely.

## memcached

```nginx
location / {
    set $memcached_key "$uri?$args";
    memcached_pass 127.0.0.1:11211;
    error_page 404 502 504 = @app;      # not found: ask the application
}
location @app { proxy_pass http://127.0.0.1:8000; }
```

The server only reads. The application writes the values, under the key as nginx makes it: spaces, control characters and `%` are escaped. Only a key of more than 250 bytes, which memcached does not accept, becomes `sha256-` and the hash of the key before escaping.

## Security

- **Whoever can reach the port of an application server can run code there.** Use a local socket. The server warns when requests go to another computer without encryption.
- These headers never become parameters: `Proxy`, `Redirect-Status`, names with an underscore (`underscores_in_headers`), and claims about the client from senders that are not trusted. Two headers with the same parameter name are refused.
- `PHP_VALUE`, `PHP_ADMIN_VALUE` and `UWSGI_*` change the settings of the application server, so they cannot contain variables.

## Differences from nginx

- `CONTENT_LENGTH` is always the number of bytes that follow, so 0 instead of empty.
- An empty `PATH_INFO` is not sent to FastCGI. Connection headers and `HTTP_CONTENT_LENGTH`, `HTTP_CONTENT_TYPE` are not sent.
- Responses are held in memory up to `fastcgi_buffers`, never in temporary files.
- `fastcgi_keep_conn on` is refused: a waiting connection blocks a PHP process, and it has made attacks on PHP possible.
- A FastCGI response counts as complete only with its end record. After a crash the client sees an error or a broken transfer, not a short page.
- Bodies of unknown length are saved completely before the application gets them. An application that answers at length before it has read the request body waits until it has read it.
