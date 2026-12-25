# PHP

NETWebServer can use PHP in two ways, and one line changes between them:

| `php_mode` | Who runs PHP | Use it when |
|---|---|---|
| `standalone` (default) | You: PHP-FPM, a container, a service of your own | PHP is set up already, or runs on another computer |
| `managed` | A service of NETWebServer for each site, with its own account | You want the same on Windows and Linux, with recycling, limits and separation already done |
| `development` | You, in a terminal | On your own computer, and never where others can reach it |

PHP is never part of the web server's own process. A fault or an attack in PHP reaches only the account that PHP runs as.

## Managed PHP

1. Install PHP. On Windows: the *non-thread-safe* build in `C:\Program Files\PHP\current`, and the current Visual C++ runtime. On Linux: the package `php-fpm`. Its own service is not needed: `systemctl disable --now php8.5-fpm`.
2. Set up a pool for the site:

   ```powershell
   tools\windows\New-PhpPool.ps1 -Name blog -SiteRoot D:\sites\blog -Writable wp-content\uploads
   ```

   ```bash
   sudo tools/linux/new-php-pool.sh --name blog --site-root /srv/blog --writable wp-content/uploads
   ```

3. Add what the script prints to `netwebserver.conf`:

   ```nginx
   php_mode managed;
   include  php/*.conf;

   http {
       server {
           listen 80;
           root   /srv/blog;
           index  index.php;

           location /        { try_files $uri $uri/ /index.php$is_args$args; }
           location ~ \.php$ {
               fastcgi_pass php:blog;
               php_deny     wp-content/uploads;
           }
       }
   }
   ```

4. Check and reload: `netwebserver -t`, then `-s reload`. On Linux, restart the web server after setting up a new pool, because it has joined the pool's group.

**One pool for each site.** Sites in one pool can read each other's files and passwords.

### Settings of a pool

They are in `conf/php/NAME.conf`, which the setup script writes. Edit that file or run the script again. A reload of the web server is enough: the pool notices the change and replaces its workers one half after the other, so no request is lost.

```nginx
php_pool blog {
    binary        "C:/Program Files/PHP/current/php-cgi.exe";
    workers       8;       # requests at the same time
    max_requests  500;     # then a worker is replaced
    memory_limit  256m;    # for each script
    queue         200 timeout=30s;
    php_value     display_errors Off;
}
```

| Directive | Default | Meaning |
|---|---|---|
| `binary` | looks in the usual places | `php-cgi.exe` on Windows, `php-fpm` or `php-cgi` on Linux |
| `ini` | that of PHP | Another `php.ini` |
| `workers` | 2 for each processor, 4 to 32 | Requests that run at the same time |
| `max_requests` | 500 | Limits what a leak in an extension can do |
| `memory_limit` | 256m | For one script. On Windows, a worker that uses 128 MB more is ended. |
| `queue` | 200 timeout=30s | Requests that wait for a worker. The others get 503. |
| `php_value` | | Any setting of PHP, except those that the safety of the pool depends on |
| `mode`, `server` | | `mode standalone; server 127.0.0.1:9000;` takes one pool out of `php_mode managed` |
| `account`, `data`, `sockets` | set by the script | Where the pool runs and keeps its files |

This file must not contain passwords, because the pool can read it.

### After an update of PHP

Restart or reload the pool: `systemctl reload netwebserver-php@blog`, or `sc.exe control NETWebServerPhp-blog paramchange`. On Windows the files of a PHP that runs cannot be replaced. Install the new version into a new folder, then run the setup script with `-PhpPath`.

### Watching it

- `metrics` has `netwebserver_php_pool_up`, `_php_workers_running`, `_php_worker_crashes_total` and `_php_memory_bytes` for each pool.
- Messages of PHP are in the log of the pool: `C:\ProgramData\NETWebServer\php\NAME\log\pool.log`, or `/var/lib/netwebserver-php/NAME/log/pool.log`.

## Standalone PHP

```nginx
php_pool blog { server unix:/run/php/php-fpm.sock; }   # and then fastcgi_pass php:blog;
```

or without a pool, as in nginx: `fastcgi_pass 127.0.0.1:9000;`. More about this is in `docs/application-backends.md`.

**On Windows, `php-cgi` on a port accepts connections from every program on the computer,** and whoever connects can run code as its account. It also ends after 500 requests unless something starts it again. Managed pools have neither problem.

## Moving from one to the other

Put `server` into the file of the pool and leave it there. Then `php_mode standalone;` or `php_mode managed;` with a reload is the whole change. Requests in progress finish where they started.

## WordPress

The example above is complete. Tested on Windows 10 and Ubuntu 26.04 with MariaDB: installation, sign-in, readable addresses, posts, and uploads with generated sizes.

- **It needs the extensions** `mysqli`, `curl`, `gd`, `mbstring`, `openssl`, `intl`, `zip`, `fileinfo` and `exif`. PHP for Windows has them, but turned off: list them in a `php.ini`, and name it with `-Ini`.
- **Plugins and updates from its own pages do not work,** because PHP cannot change its own program files. This is what stops most attacks on WordPress from staying. Either update from outside, or set the pool up with `-WritableCode` (`--writable-code`) while you update, and again without it afterwards.

## Laravel

`root` is the folder `public`, but PHP needs the whole project:

```bash
sudo tools/linux/new-php-pool.sh --name shop --site-root /srv/shop --writable storage --writable bootstrap/cache
```

## Development

```nginx
php_mode development;
php_pool blog { workers 2; }
```

Start `netwebserver`, and in another terminal `netwebserver-php-host --pool blog -c conf/php/blog.conf -p . --dev`. PHP then has all your rights, and both programs warn about it.
