# Real application servers

`check.py` starts PHP-FPM, uWSGI, gunicorn and memcached, puts NETWebServer in front of them, and checks that requests, uploads, errors and attacks behave as they should. With `--wordpress` it also installs WordPress and uses it as a visitor and an editor. With `--laravel` it opens a Laravel application.

It needs Linux and Python 3. Nothing has to be installed as root: unpack the packages of the distribution into one folder and name it.

```
mkdir apps && cd apps
apt-get download php8.3-fpm php8.3-cli php8.3-common php8.3-opcache php8.3-sqlite3 php8.3-mbstring php8.3-xml php8.3-curl memcached uwsgi-core uwsgi-plugin-python3
for p in *.deb; do dpkg-deb -x "$p" root; done      # and any library that ldd reports as missing
python3 check.py --root apps/root --gunicorn <folder with the unpacked gunicorn wheel> --server <path to netwebserver>
```

- `--wordpress`: a folder with the unpacked `wordpress` files and the plugin `sqlite-database-integration` in `wp-content/plugins`. It is copied first.
- `--laravel`: a folder made with `composer create-project laravel/laravel`. Its `storage` folder and database are written to.
