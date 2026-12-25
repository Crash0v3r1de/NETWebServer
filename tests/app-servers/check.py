#!/usr/bin/env python3
"""Runs NETWebServer in front of real application servers. See README.md."""
import argparse
import glob
import hashlib
import http.client
import json
import os
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import urllib.parse

PORT = 18100
UWSGI, SCGI, GUNICORN, MEMCACHED = 18101, 18102, 18103, 18104

CONFIG = """
pid %(folder)s/pid;
error_log %(folder)s/logs/error.log;
http {
    access_log off;
    client_max_body_size 50m;
    upstream php { server unix:%(folder)s/php.sock; }
    server {
        listen 127.0.0.1:%(port)d default_server;
        root %(folder)s/www;
        index index.php;
        location ~ \\.php$ { fastcgi_pass php; }
        location /info/ { fastcgi_split_path_info ^/info(/.+?\\.php)(/.*)$; fastcgi_pass php; }
        location /unchecked/ { fastcgi_script_check off; fastcgi_pass php; }
        location /uwsgi/ { uwsgi_pass 127.0.0.1:%(uwsgi)d; }
        location /scgi/ { scgi_pass 127.0.0.1:%(scgi)d; }
        location /gunicorn/ { uwsgi_pass 127.0.0.1:%(gunicorn)d; }
        location /cache/ { set $memcached_key $uri; memcached_pass 127.0.0.1:%(memcached)d; error_page 404 = @app; }
        location @app { uwsgi_pass 127.0.0.1:%(uwsgi)d; }
    }
    server {
        listen 127.0.0.1:%(port)d;
        server_name blog.example;
        root %(folder)s/wordpress;
        index index.php;
        location / { try_files $uri $uri/ /index.php$is_args$args; }
        location ~ \\.php$ { fastcgi_param SERVER_SOFTWARE nginx; fastcgi_pass php; }
    }
    server {
        listen 127.0.0.1:%(port)d;
        server_name laravel.example;
        root %(laravel)s/public;
        index index.php;
        location / { try_files $uri $uri/ /index.php?$query_string; }
        location ~ \\.php$ { fastcgi_pass php; }
    }
}
"""

FPM = """
[global]
error_log = %(folder)s/logs/fpm.log
daemonize = no
[www]
listen = %(folder)s/php.sock
pm = static
pm.max_children = 4
pm.max_requests = 50
catch_workers_output = yes
"""

SHOW_PHP = """<?php
if (isset($_GET['warn'])) { error_log("line one\\nline two"); }
if (isset($_GET['crash'])) { echo str_repeat('x', 100000); flush(); posix_kill(getmypid(), 9); }
if (isset($_GET['status'])) { http_response_code((int)$_GET['status']); }
if (isset($_GET['big'])) { for ($i = 0; $i < 200; $i++) { echo str_repeat(chr(97 + $i % 26), 50000); } exit; }
header('Content-Type: application/json');
$files = array_map(fn($f) => [$f['name'], $f['size'], md5_file($f['tmp_name'])], $_FILES);
echo json_encode(['server' => $_SERVER, 'get' => $_GET, 'post' => $_POST, 'files' => $files, 'body' => md5(file_get_contents('php://input')), 'memory' => ini_get('memory_limit')]);
"""

APP_PY = """
import hashlib, json
def application(environ, start_response):
    body = environ['wsgi.input'].read(int(environ.get('CONTENT_LENGTH') or 0))
    output = json.dumps({'body': hashlib.md5(body).hexdigest(), 'server': {k: v for k, v in environ.items() if isinstance(v, str)}}).encode()
    headers = [('Content-Type', 'application/json')]
    if 'chunked' in environ.get('QUERY_STRING', ''):
        start_response('200 OK', headers)
        return [output[:10], output[10:]]
    start_response('404 Not Found' if 'missing' in environ['PATH_INFO'] else '200 OK', headers + [('Content-Length', str(len(output)))])
    return [output]
"""

problems = 0


def check(name, condition, detail=""):
    global problems
    if condition:
        print(f"ok      {name}")
    else:
        problems += 1
        print(f"FAILED  {name}: {str(detail)[:600]}")


def ask(target, method="GET", body=None, headers=None, host=None, chunked=False):
    connection = http.client.HTTPConnection("127.0.0.1", PORT, timeout=60)
    headers = dict(headers or {})
    if host:
        headers["Host"] = host
    connection.request(method, target, body=iter([body]) if chunked else body, headers=headers, encode_chunked=chunked)
    response = connection.getresponse()
    try:
        data = response.read()
    except (http.client.IncompleteRead, ConnectionError):
        data = None
    connection.close()
    return response, data


def md5(data):
    return hashlib.md5(data).hexdigest()


def form(files, fields):
    line = "----form"
    parts = [f'--{line}\r\nContent-Disposition: form-data; name="{k}"\r\n\r\n{v}\r\n'.encode() for k, v in fields.items()]
    parts += [f'--{line}\r\nContent-Disposition: form-data; name="{k}"; filename="{n}"\r\nContent-Type: {t}\r\n\r\n'.encode() + d + b"\r\n" for k, (n, t, d) in files.items()]
    return b"".join(parts) + f"--{line}--\r\n".encode(), {"Content-Type": f"multipart/form-data; boundary={line}"}


def check_php(folder):
    response, data = ask("/show.php?a=1&b=%20x", headers={"X-Test": "yes", "Proxy": "evil", "X-Forwarded-Proto": "https", "Redirect-Status": "7"})
    server = json.loads(data)["server"]
    check("php answers", response.status == 200 and json.loads(data)["get"] == {"a": "1", "b": " x"}, data)
    check("php sees the request", server["HTTP_X_TEST"] == "yes" and server["SCRIPT_NAME"] == server["PHP_SELF"] == "/show.php", server)
    check("php sees no dangerous headers", not {"HTTP_PROXY", "HTTP_X_FORWARDED_PROTO", "HTTP_REDIRECT_STATUS"} & server.keys(), server)
    response, data = ask("/show.php", "POST", "x=1&y[]=2", {"Content-Type": "application/x-www-form-urlencoded"})
    check("php reads a form", json.loads(data)["post"] == {"x": "1", "y": ["2"]}, data)
    upload = os.urandom(20_000_000)
    body, headers = form({"file": ("a.bin", "application/octet-stream", upload)}, {"title": "t"})
    response, data = ask("/show.php", "POST", body, headers)
    check("php gets a 20 MB upload", json.loads(data)["files"] == {"file": ["a.bin", len(upload), md5(upload)]}, data)
    response, data = ask("/show.php", "PUT", upload, chunked=True)
    check("php gets a chunked body", json.loads(data)["body"] == md5(upload), data)
    response, data = ask("/show.php?big")
    check("php sends 10 MB", data is not None and len(data) == 10_000_000, len(data or b""))
    check("php sets the status", ask("/show.php?status=418")[0].status == 418)
    response, data = ask("/show.php", "HEAD")
    check("head has no body", response.status == 200 and data == b"", data)
    response, data = ask("/show.php?crash")
    check("a crash is not a complete response", data is None, len(data or b""))
    check("php goes on after a crash", ask("/show.php")[0].status == 200)
    ask("/show.php?warn")
    log = open(f"{folder}/logs/error.log").read()
    check("php messages are in one line of the log", re.search(r"line one.*line two", log), log[-500:])
    response, data = ask("/info/show.php/extra/path")
    check("path info", response.status == 200 and json.loads(data)["server"].get("PATH_INFO") == "/extra/path", data)
    for target in ("/cat.jpg/x.php", "/cat.jpg%00.php", "/show.php%20", "/show.php/", "/../show.php/../cat.jpg/.php", "/missing.php"):
        response, data = ask(target)
        check(f"not run: {target}", response.status in (400, 404) and b"EXECUTED" not in data, (response.status, data))
    response, data = ask("/unchecked/cat.jpg")
    check("php-fpm refuses the picture as well", b"EXECUTED" not in data, data)
    response, data = ask("/show.php", headers={"PHP_VALUE": "memory_limit=1M", "PHP-VALUE": "memory_limit=1M"})
    check("settings cannot be injected", json.loads(data)["memory"] != "1M", data)
    statuses = {ask("/show.php")[0].status for _ in range(300)}
    check("300 requests while workers are replaced", statuses == {200}, statuses)


def check_python(name, prefix):
    response, data = ask(f"{prefix}a%20b?c=d", "POST", b"hello" * 20000)
    result = json.loads(data)
    check(f"{name} answers", response.status == 200 and result["body"] == md5(b"hello" * 20000), data)
    check(f"{name} sees the path", result["server"]["PATH_INFO"] == f"{prefix}a b" and result["server"]["QUERY_STRING"] == "c=d", data)
    response, data = ask(f"{prefix}?chunked", "POST", b"x" * 50000, chunked=True)
    check(f"{name} with bodies of unknown length", response.status == 200 and json.loads(data)["body"] == md5(b"x" * 50000), data)
    check(f"{name} sets the status", ask(f"{prefix}missing")[0].status == 404)


def check_memcached():
    with socket.create_connection(("127.0.0.1", MEMCACHED)) as client:
        client.sendall(b"set /cache/a.css 0 0 100000\r\n" + b"v" * 100000 + b"\r\n")
        client.recv(100)
    for _ in range(3):
        response, data = ask("/cache/a.css")
        check("memcached gives the value", response.status == 200 and data == b"v" * 100000 and response.headers["Content-Type"].startswith("text/css"), response.headers)
    response, data = ask("/cache/other")
    check("the application answers if there is no value", json.loads(data)["server"]["PATH_INFO"] == "/cache/other", data)


def check_wordpress():
    host = "blog.example"
    fields = urllib.parse.urlencode({"weblog_title": "Test blog", "user_name": "editor", "admin_password": "Kx9-test-Pw!", "admin_password2": "Kx9-test-Pw!", "admin_email": "editor@blog.example", "pw_weak": "1", "language": ""})
    kind = {"Content-Type": "application/x-www-form-urlencoded"}
    response, data = ask("/wp-admin/install.php?step=2", "POST", fields, kind, host)
    check("wordpress installs", b"wp-login.php" in data and b"Success" in data, data[-800:])
    response, data = ask("/", host=host)
    check("wordpress home page", response.status == 200 and b"Test blog" in data, data[:500])
    response, data = ask("/wp-login.php", "POST", urllib.parse.urlencode({"log": "editor", "pwd": "Kx9-test-Pw!", "testcookie": "1"}), {**kind, "Cookie": "wordpress_test_cookie=WP%20Cookie%20check"}, host)
    cookies = "; ".join(c.split(";")[0] for c in response.headers.get_all("Set-Cookie") or [])
    check("wordpress login", response.status == 302 and "wordpress_logged_in" in cookies, (response.status, cookies))
    response, data = ask("/wp-admin/index.php", headers={"Cookie": cookies}, host=host)
    check("wordpress dashboard", response.status == 200 and b"Dashboard" in data, response.status)
    page = ask("/wp-admin/options-permalink.php", headers={"Cookie": cookies}, host=host)[1]
    token = re.search(rb'name="_wpnonce" value="(\w+)"', page)
    fields = urllib.parse.urlencode({"_wpnonce": token[1].decode() if token else "", "selection": "/%postname%/", "permalink_structure": "/%postname%/", "submit": "Save"})
    response, data = ask("/wp-admin/options-permalink.php", "POST", fields, {**kind, "Cookie": cookies}, host)
    check("wordpress saves settings", response.status in (200, 302), response.status)
    nonce = ask("/wp-admin/admin-ajax.php?action=rest-nonce", headers={"Cookie": cookies}, host=host)[1].decode()
    rest = {"Cookie": cookies, "X-WP-Nonce": nonce}
    response, data = ask("/wp-json/wp/v2/posts", "POST", json.dumps({"title": "Hello from the test", "content": "Text", "status": "publish"}), {**rest, "Content-Type": "application/json"}, host)
    check("wordpress saves a post", response.status == 201, data[:500])
    picture = bytes.fromhex("89504e470d0a1a0a0000000d4948445200000001000000010802000000907753de0000000c4944415408d763f8cfc000000301010018dd8db00000000049454e44ae426082")
    response, data = ask("/wp-json/wp/v2/media", "POST", picture, {**rest, "Content-Type": "image/png", "Content-Disposition": 'attachment; filename="dot.png"'}, host)
    check("wordpress takes an upload", response.status == 201, data[:500])
    if response.status == 201:
        path = urllib.parse.urlparse(json.loads(data)["source_url"]).path
        response, data = ask(path, host=host)
        check("the upload is served", response.status == 200 and response.headers["Content-Type"] == "image/png" and data == picture, (path, response.status))
    response, data = ask("/hello-from-the-test/", host=host)
    check("wordpress shows the post at its readable address", response.status == 200 and b"Hello from the test" in data, response.status)
    # A path that is no file must reach WordPress with its query.
    response, data = ask("/?s=Hello", host=host)
    check("wordpress search", response.status == 200 and b"Hello from the test" in data, response.status)
    response, data = ask("/no/such/page/?x=1", host=host)
    check("wordpress shows its own 404", response.status == 404 and b"Test blog" in data, (response.status, data[:300]))
    check("wordpress styles", ask("/wp-includes/css/dashicons.min.css", host=host)[0].headers["Content-Type"].startswith("text/css"))


def check_laravel():
    response, data = ask("/", host="laravel.example")
    check("laravel home page", response.status == 200 and b"Laravel" in data and "laravel" in str(response.headers).lower(), (response.status, data[:800]))
    response, data = ask("/up", host="laravel.example")
    check("laravel route", response.status == 200, (response.status, data[:300]))
    response, data = ask("/no-such-route?x=1", host="laravel.example")
    check("laravel shows its own 404", response.status == 404 and b"Not Found" in data and len(data) > 1000, (response.status, data[:300]))


def wait_for(address, process):
    for _ in range(100):
        with socket.socket(socket.AF_UNIX if isinstance(address, str) else socket.AF_INET) as client:
            try:
                client.connect(address)
                return
            except OSError:
                if process.poll() is not None:
                    break
                time.sleep(0.1)
    raise SystemExit(f"{process.args[0]} did not start")


def main():
    options = argparse.ArgumentParser()
    for name in ("root", "gunicorn", "server"):
        options.add_argument(f"--{name}", required=True)
    for name in ("wordpress", "laravel"):
        options.add_argument(f"--{name}")
    args = options.parse_args()
    root = os.path.abspath(args.root)
    environment = {**os.environ, "LD_LIBRARY_PATH": f"{root}/usr/lib/x86_64-linux-gnu", "PYTHONPATH": os.path.abspath(args.gunicorn), "PHP_INI_SCAN_DIR": "", "PYTHONDONTWRITEBYTECODE": "1"}
    with tempfile.TemporaryDirectory() as folder:
        os.makedirs(f"{folder}/logs")
        os.makedirs(f"{folder}/www/unchecked")
        files = {
            "www/show.php": SHOW_PHP, "www/cat.jpg": "<?php echo 'EXE', 'CUTED';", "www/unchecked/cat.jpg": "<?php echo 'EXE', 'CUTED';", "app.py": APP_PY,
            "fpm.conf": FPM % {"folder": folder},
            "server.conf": CONFIG % {"folder": folder, "port": PORT, "uwsgi": UWSGI, "scgi": SCGI, "gunicorn": GUNICORN, "memcached": MEMCACHED, "laravel": os.path.abspath(args.laravel or folder)},
        }
        for name, text in files.items():
            with open(f"{folder}/{name}", "w") as file:
                file.write(text)
        if args.wordpress:
            shutil.copytree(args.wordpress, f"{folder}/wordpress")
            plugin = f"{folder}/wordpress/wp-content/plugins/sqlite-database-integration"
            with open(f"{plugin}/db.copy") as source, open(f"{folder}/wordpress/wp-content/db.php", "w") as target:
                target.write(source.read().replace("{SQLITE_IMPLEMENTATION_FOLDER_PATH}", plugin).replace("{SQLITE_PLUGIN}", "sqlite-database-integration/load.php"))
            with open(f"{folder}/wordpress/wp-config-sample.php") as source, open(f"{folder}/wordpress/wp-config.php", "w") as target:
                # No request to the outside.
                target.write(source.read().replace("/* That's all", "define('WP_HTTP_BLOCK_EXTERNAL', true); define('DISABLE_WP_CRON', true);\n/* That's all"))
        modules = os.path.dirname(glob.glob(f"{root}/usr/lib/php/*/mbstring.so")[0])
        order = ["pdo", "xml", "dom", "simplexml", "xmlreader", "xmlwriter", "mbstring", "curl", "ctype", "fileinfo", "iconv", "posix", "tokenizer", "sqlite3", "pdo_sqlite"]
        php = [f"{root}/usr/sbin/php-fpm8.3", "-n", "-y", f"{folder}/fpm.conf", "-d", f"extension_dir={modules}", "-d", "upload_max_filesize=40M", "-d", "post_max_size=40M", "-d", "log_errors=1"]
        for module in order:
            php += ["-d", f"extension={module}.so"]
        commands = [
            (php, f"{folder}/php.sock"),
            ([f"{root}/usr/bin/uwsgi-core", "--plugin-dir", f"{root}/usr/lib/uwsgi/plugins", "--plugin", "python312", "--wsgi-file", f"{folder}/app.py", "--socket", f"127.0.0.1:{UWSGI}", "--scgi-socket", f"127.0.0.1:{SCGI}", "--master", "--die-on-term"], ("127.0.0.1", UWSGI)),
            ([sys.executable, "-m", "gunicorn", "--protocol", "uwsgi", "--chdir", folder, "--bind", f"127.0.0.1:{GUNICORN}", "app:application"], ("127.0.0.1", GUNICORN)),
            ([f"{root}/usr/bin/memcached", "-l", "127.0.0.1", "-p", str(MEMCACHED), "-U", "0"], ("127.0.0.1", MEMCACHED)),
            ([args.server, "-p", folder, "-c", f"{folder}/server.conf"], ("127.0.0.1", PORT)),
        ]
        processes = []
        output = open(f"{folder}/logs/output.txt", "w")
        try:
            for command, address in commands:
                processes.append(subprocess.Popen(command, env=environment, stdout=output, stderr=output, cwd=folder))
                wait_for(address, processes[-1])
            check_php(folder)
            check_python("uwsgi", "/uwsgi/")
            check_python("scgi", "/scgi/")
            check_python("gunicorn", "/gunicorn/")
            check_memcached()
            if args.wordpress:
                check_wordpress()
            if args.laravel:
                check_laravel()
        finally:
            for process in reversed(processes):
                process.terminate()
                process.wait()
            if problems or len(processes) < len(commands) or processes[-1].returncode not in (0, -15):
                output.close()
                for name in ("output.txt", "error.log", "fpm.log"):
                    if os.path.exists(f"{folder}/logs/{name}"):
                        print(f"--- {name}\n" + open(f"{folder}/logs/{name}", errors="replace").read()[-3000:])
    print(f"{problems} problems")
    return problems > 0


if __name__ == "__main__":
    sys.exit(main())
