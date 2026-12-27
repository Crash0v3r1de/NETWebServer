# Examples

Complete configurations for common tasks. Each one is checked by a test, so the server accepts it. Replace names, addresses and paths with your own.

- [A static site with HTTPS](#a-static-site-with-https)
- [A single-page application with an API](#a-single-page-application-with-an-api)
- [An application behind the proxy](#an-application-behind-the-proxy)
- [WebSocket](#websocket)
- [Several servers with health checks](#several-servers-with-health-checks)
- [A cache in front of a slow application](#a-cache-in-front-of-a-slow-application)
- [Limits against abuse](#limits-against-abuse)
- [An API with keys and quotas](#an-api-with-keys-and-quotas)
- [An internal page with a password](#an-internal-page-with-a-password)
- [Client certificates](#client-certificates)
- [Behind another load balancer](#behind-another-load-balancer)
- [gRPC](#grpc)
- [PHP](#php)
- [Downloads](#downloads)
- [Maintenance page](#maintenance-page)
- [Moving to new addresses](#moving-to-new-addresses)
- [A database behind the TCP proxy](#a-database-behind-the-tcp-proxy)
- [Many sites in separate files](#many-sites-in-separate-files)

## A static site with HTTPS

```nginx
http {
    gzip   on;
    brotli on;
    gzip_types text/css text/plain application/javascript application/json image/svg+xml;
    open_file_cache max=10000 inactive=60s;

    server {
        listen 80 default_server;
        return 301 https://$host$request_uri;
    }

    server {
        listen 443 ssl;
        http2  on;
        server_name www.example.com;
        ssl_certificate     certs/www.pem;
        ssl_certificate_key certs/www.key;

        root /srv/www;
        add_header_inherit merge;
        add_header Strict-Transport-Security "max-age=31536000" always;
        add_header X-Content-Type-Options    nosniff always;
        add_header Content-Security-Policy   "default-src 'self'" always;

        location / {
            try_files $uri $uri/ =404;
            expires   5m;
        }
        location /assets/ {
            expires    365d;                       # for names that change with the content
            add_header Cache-Control "immutable";
        }
        error_page 404 /404.html;
    }
}
```

`default_server` with `$host` redirects to whatever name the client sends. If that bothers you, write the name of the site instead. For HTTP/3, add `listen 443 quic;`, see [HTTP/3](http3.md).

## A single-page application with an API

Addresses that are not files get the page, and `/api/` goes to the application.

```nginx
http {
    server {
        listen 80;
        root /srv/app;

        location / {
            try_files $uri /index.html;
        }
        location = /index.html {
            add_header Cache-Control "no-cache";
        }
        location /api/ {
            proxy_pass http://127.0.0.1:5000;
        }
    }
}
```

## An application behind the proxy

For Node.js, ASP.NET Core, Django with gunicorn and everything else that speaks HTTP.

```nginx
http {
    server {
        listen 443 ssl;
        server_name app.example.com;
        ssl_certificate     certs/app.pem;
        ssl_certificate_key certs/app.key;
        client_max_body_size 20m;

        location / {
            proxy_pass http://127.0.0.1:5000;
            proxy_set_header Host $host;
            proxy_read_timeout 120s;
        }
    }
}
```

- `X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Host` are sent by themselves, and what the client claims about them is removed.
- The application should listen only on `127.0.0.1`, and trust these headers only from there.
- A `proxy_pass` with a path replaces the path of the location, see [configuration](configuration.md#the-address-after-proxy_pass).

## WebSocket

```nginx
http {
    server {
        listen 80;
        location /live/ {
            proxy_pass http://127.0.0.1:5000;
            proxy_set_header Upgrade    $http_upgrade;
            proxy_set_header Connection upgrade;
            proxy_read_timeout 1h;                 # how long both may be silent
        }
    }
}
```

## Several servers with health checks

```nginx
http {
    upstream app {
        least_conn;
        server 10.0.0.11:8080;
        server 10.0.0.12:8080;
        server 10.0.0.13:8080 backup;              # only if the others have failed

        health_check uri=/healthz interval=5s;
    }

    server {
        listen 80;
        location / {
            proxy_pass http://app;
            proxy_next_upstream error timeout http_503;
        }
    }
}
```

To update a server without failed requests: mark it with `drain`, reload, wait until `netwebserver_upstream_active_requests` is 0, update it, remove `drain`, reload. More in [load balancing](load-balancing.md).

## A cache in front of a slow application

```nginx
http {
    proxy_cache_path /var/cache/netwebserver keys_zone=pages:10m max_size=2g inactive=1d;

    server {
        listen 80;
        location / {
            proxy_pass  http://127.0.0.1:5000;
            proxy_cache pages;
            proxy_cache_valid 200 1m;              # if the application says nothing
            proxy_cache_use_stale error timeout updating http_502 http_503;
            proxy_cache_background_update on;

            proxy_cache_bypass $cookie_session;    # never answer users who are signed in from the cache
            proxy_no_cache     $cookie_session;    # and never store their pages
            add_header X-Cache $upstream_cache_status always;
        }
    }
}
```

`cookie_session` is the cookie of your application. **Without these two lines, somebody could see the page of somebody else** if the application does not mark it as private. As an installed service on Linux, the server may write only below `/var/lib/netwebserver`: use a folder there, or allow another one with `systemctl edit netwebserver` and `ReadWritePaths=`.

## Limits against abuse

```nginx
http {
    limit_req_zone  $binary_remote_addr zone=pages:10m  rate=20r/s;
    limit_req_zone  $binary_remote_addr zone=signin:10m rate=5r/m;
    limit_conn_zone $binary_remote_addr zone=busy:10m;
    limit_req_status  429;
    limit_conn_status 429;

    server {
        listen 80;
        limit_conn busy 20;

        location / {
            limit_req  zone=pages burst=40 nodelay;
            proxy_pass http://127.0.0.1:5000;
        }
        location = /login {
            limit_req  zone=signin burst=5 nodelay;
            proxy_pass http://127.0.0.1:5000;
        }
    }
}
```

Try new limits with `limit_req_dry_run on;` first: the log says who would have been refused, and nobody is.

## An API with keys and quotas

```nginx
http {
    quota_zone $api_key_name zone=daily:1m period=day;

    server {
        listen 443 ssl;
        server_name api.example.com;
        ssl_certificate     certs/api.pem;
        ssl_certificate_key certs/api.key;

        location / {
            auth_api_key      "api";
            auth_api_key_file api-keys.txt;
            quota             zone=daily limit=10000;
            proxy_set_header  X-Customer $api_key_name;
            proxy_set_header  X-API-Key  "";
            proxy_pass        http://127.0.0.1:5000;
        }
    }
}
```

`netwebserver --new-api-key customer-a` makes a key and the line for `api-keys.txt`. Tokens, CORS and copies of requests are in [API gateway](api-gateway.md).

## An internal page with a password

From the office without a password, from elsewhere with one:

```nginx
http {
    server {
        listen 443 ssl;
        server_name intern.example.com;
        ssl_certificate     certs/intern.pem;
        ssl_certificate_key certs/intern.key;
        root /srv/intern;

        satisfy any;
        allow 192.0.2.0/24;
        deny  all;
        auth_basic           "Internal";
        auth_basic_user_file users.txt;
    }
}
```

`netwebserver --hash-password ada` asks for the password and prints the line for `users.txt`.

## Client certificates

```nginx
http {
    server {
        listen 443 ssl;
        server_name machines.example.com;
        ssl_certificate        certs/machines.pem;
        ssl_certificate_key    certs/machines.key;
        ssl_client_certificate certs/company-ca.pem;
        ssl_verify_client      on;

        location / {
            proxy_set_header X-Client $ssl_client_s_dn;
            proxy_pass http://127.0.0.1:5000;
        }
    }
}
```

## Behind another load balancer

Without this, every request seems to come from the load balancer, and limits hit everybody at once.

```nginx
http {
    set_real_ip_from 10.0.0.5;
    real_ip_header   X-Forwarded-For;

    server {
        listen 80;
        location / { proxy_pass http://127.0.0.1:5000; }
    }
}
```

Name only addresses that you control. If the load balancer sends the PROXY protocol, use `listen 80 proxy_protocol;` and `real_ip_header proxy_protocol;`.

## gRPC

```nginx
http {
    server {
        listen 443 ssl;
        http2  on;
        server_name grpc.example.com;
        ssl_certificate     certs/grpc.pem;
        ssl_certificate_key certs/grpc.key;

        location /shop.Orders/ { grpc_pass grpc://10.0.0.11:50051; }
        location /             { return 404; }
    }
}
```

## PHP

With PHP that is already running, for example PHP-FPM:

```nginx
http {
    server {
        listen 80;
        root  /srv/blog;
        index index.php;

        location /        { try_files $uri $uri/ /index.php$is_args$args; }
        location ~ \.php$ {
            fastcgi_pass unix:/run/php/php-fpm.sock;
            php_deny     wp-content/uploads;
        }
    }
}
```

The server can also run PHP itself, with an account for each site, on Windows too. [PHP](php.md) explains it.

## Downloads

```nginx
http {
    server {
        listen 80;
        location /files/ {
            alias /srv/files/;
            autoindex on;
            add_header Content-Disposition attachment;
            add_header X-Content-Type-Options nosniff;
        }
    }
}
```

Interrupted downloads can go on where they stopped. These headers also keep a browser from running uploaded files as pages of your site.

## Maintenance page

Create the file to turn it on, and delete it to turn it off. No reload is needed.

```nginx
http {
    server {
        listen 80;
        root /srv/www;

        if (-f /srv/maintenance) { return 503; }
        error_page 503 @maintenance;

        location / { proxy_pass http://127.0.0.1:5000; }
        location @maintenance {
            root /srv/errors;
            rewrite ^ /maintenance.html break;
            add_header Retry-After 600 always;
        }
    }
}
```

## Moving to new addresses

```nginx
http {
    map $uri $new_address {
        default          "";
        /old-page        /new-page;
        ~^/news/(\d+)$   /articles/$1;
    }

    server {
        listen 80;
        server_name example.com;
        root /srv/www;
        if ($new_address) { return 301 $new_address; }
        rewrite ^/blog/(.*)$ /journal/$1 permanent;
    }
}
```

## A database behind the TCP proxy

```nginx
stream {
    upstream database {
        server 10.0.0.21:5432;
        server 10.0.0.22:5432 backup;
        health_check interval=5s;
    }
    server {
        listen 10.0.0.5:5432;
        allow 10.0.0.0/24;
        deny  all;
        proxy_pass database;
        proxy_timeout 1h;
    }
}
```

More in [TCP proxy](tcp-proxy.md), also how to choose a server by TLS name without decrypting.

## Many sites in separate files

```nginx
error_log  logs/error.log warn;
log_rotate size=100m daily keep=14 gzip;

http {
    include sites/*.conf;                          # one file for each site, in conf/sites

    server {                                       # everything that has no file
        listen 80 default_server;
        return 444;
    }
}
```
