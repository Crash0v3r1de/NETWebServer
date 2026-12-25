#!/usr/bin/env python3
"""Compares what applications get from NETWebServer and from nginx. See README.md."""
import argparse
import os
import socket
import struct
import sys
import tempfile
import threading

from compare import CLOSE, chunked, request, send, simplify_response, start

BACKENDS = {"fastcgi": 18090, "uwsgi": 18091, "scgi": 18092, "memcached": 18093}
NGINX = 18081
OURS = 18082

CONFIG = """
%(main)s
events { }
http {
    access_log off;
    %(http)s
    server {
        listen 127.0.0.1:%(port)d;
        server_name shop.example;
        root %(root)s;
        location ~ [^/]\\.php(/|$) { include %(files)s/snippets/fastcgi-php.conf; fastcgi_pass 127.0.0.1:18090; }
        location /front/ { try_files $uri /index.php$is_args$args; }
        location /dir/ { include %(files)s/fastcgi.conf; fastcgi_index index.php; fastcgi_pass 127.0.0.1:18090; }
        location /python/ { include %(files)s/uwsgi_params; uwsgi_pass 127.0.0.1:18091; }
        location /modifier/ { include %(files)s/uwsgi_params; uwsgi_modifier1 5; uwsgi_modifier2 2; uwsgi_pass 127.0.0.1:18091; }
        location /scgi/ { include %(files)s/scgi_params; scgi_param PATH_INFO $document_uri; scgi_pass 127.0.0.1:18092; }
        location /cache/ { set $memcached_key "$uri?$args"; memcached_gzip_flag 2; error_page 404 = @app; memcached_pass 127.0.0.1:18093; }
        location @app { return 200 "from the application"; }
    }
}
"""

CASES = {
    "script": request("/index.php?a=b&c", [CLOSE, "User-Agent: test", "Cookie: a=b"]),
    "script in a folder": request("/dir/", [CLOSE]),
    "path after the script": request("/index.php/a%20b/c?x", [CLOSE]),
    "missing script": request("/missing.php", [CLOSE]),
    "uploaded picture": request("/cat.jpg/x.php", [CLOSE]),
    "front controller": request("/front/shop/item?id=5", [CLOSE]),
    "front controller without a query": request("/front/shop", [CLOSE]),
    "head": request("/index.php", [CLOSE], "HEAD"),
    "post": request("/index.php", [CLOSE, "Content-Type: a/b", "Content-Length: 5"], "POST", b"hello"),
    "large post": request("/index.php", [CLOSE, "Content-Length: 100000"], "POST", b"x" * 100000),
    "chunked post": request("/index.php", [CLOSE, "Transfer-Encoding: chunked"], "POST", chunked(b"hello", b" world")),
    "repeated header": request("/index.php", [CLOSE, "X-A: 1", "X-A: 2", "Cookie: a", "Cookie: b"]),
    "underscore header": request("/index.php", [CLOSE, "X_Under: 1"]),
    "proxy header": request("/index.php", [CLOSE, "Proxy: http://evil"]),
    "forged forwarding": request("/index.php", [CLOSE, "X-Forwarded-Proto: https", "X-Real-IP: 6.6.6.6"]),
    "status": request("/index.php?reply=status", [CLOSE]),
    "redirect": request("/index.php?reply=redirect", [CLOSE]),
    "line feeds": request("/index.php?reply=feeds", [CLOSE]),
    "headers": request("/index.php?reply=headers", [CLOSE]),
    "not a head": request("/index.php?reply=garbage", [CLOSE]),
    "uwsgi": request("/python/a%20b?c=d", [CLOSE, "X-A: 1"]),
    "uwsgi post": request("/python/", [CLOSE, "Content-Length: 5"], "POST", b"hello"),
    "uwsgi chunked post": request("/python/", [CLOSE, "Transfer-Encoding: chunked"], "POST", chunked(b"hello")),
    "uwsgi with a status line": request("/python/?reply=line", [CLOSE]),
    "uwsgi redirect": request("/python/?reply=redirect", [CLOSE]),
    "uwsgi modifiers": request("/modifier/", [CLOSE]),
    "scgi": request("/scgi/a%20b?c=d", [CLOSE, "X-A: 1"]),
    "scgi post": request("/scgi/", [CLOSE, "Content-Length: 5"], "POST", b"hello"),
    "scgi with a status line": request("/scgi/?reply=line", [CLOSE]),
    "value": request("/cache/a?b", [CLOSE]),
    "value with special characters": request("/cache/a%20b%25", [CLOSE]),
    "compressed value": request("/cache/zip", [CLOSE]),
    "no value": request("/cache/none", [CLOSE]),
    "post to memcached": request("/cache/a", [CLOSE, "Content-Length: 1"], "POST", b"x"),
    "very long key": request("/cache/" + "k" * 300, [CLOSE]),
}

EXPECTED = {
    "proxy header": "some programs take it as a setting (CVE-2016-5385)",
    "forged forwarding": "claims about the client are believed only from trusted proxies",
    "very long key": "a hash takes the place of a key that memcached would refuse",
}

REPLIES = {
    "status": b"Status: 404 Not Found\r\nX-A: 1\r\n\r\ntheirs",
    "redirect": b"Location: https://else.example/x\r\n\r\n",
    "feeds": b"X-A: 1\nSet-Cookie: a\nSet-Cookie: b\n\nbody",
    "headers": b"X-Powered-By: PHP\r\nX-Accel-Expires: 0\r\nContent-Length: 4\r\n\r\nbody",
    "garbage": b"no head at all\r\n\r\n",
    "line": b"HTTP/1.1 201 Created\r\nX-A: 1\r\nContent-Length: 4\r\n\r\nbody",
}

# Parameters that differ by design: ours always sends a full set and a number for the length.
OWN = {"SERVER_SOFTWARE", "REMOTE_PORT", "SERVER_PORT", "SERVER_ADDR", "SCRIPT_NAME", "GATEWAY_INTERFACE", "REMOTE_USER"}
NEVER = {"HTTP_CONNECTION", "HTTP_CONTENT_LENGTH", "HTTP_CONTENT_TYPE", "HTTP_TRANSFER_ENCODING"}


def read(stream, count):
    data = stream.read(count)
    if len(data) != count:
        raise ValueError("a request is too short")
    return data


def read_fastcgi(stream):
    data = {1: b"", 4: b"", 5: b""}
    while True:
        _, kind, number, length, padding, _ = struct.unpack(">BBHHBB", read(stream, 8))
        if number != 1:
            raise ValueError("wrong request number")
        content = read(stream, length)
        read(stream, padding)
        data[kind] += content
        if kind == 5 and not content:
            break
    pairs, rest = [], data[4]

    def size():
        nonlocal rest
        width = 4 if rest[0] > 127 else 1
        value = int.from_bytes(rest[:width], "big") & (0x7FFFFFFF if width == 4 else 127)
        rest = rest[width:]
        return value
    while rest:
        name, value = size(), size()
        pairs.append((rest[:name].decode("latin-1"), rest[name:name + value].decode("latin-1")))
        rest = rest[name + value:]
    return pairs, data[5]


def read_uwsgi(stream):
    first, length, second = struct.unpack("<BHB", read(stream, 4))
    rest, words = read(stream, length), []
    while rest:
        size = struct.unpack("<H", rest[:2])[0]
        words.append(rest[2:2 + size].decode("latin-1"))
        rest = rest[2 + size:]
    pairs = list(zip(words[::2], words[1::2]))
    return pairs + [("modifiers", f"{first} {second}")], read(stream, int(dict(pairs)["CONTENT_LENGTH"] or 0))


def read_scgi(stream):
    digits = b""
    while (byte := read(stream, 1)) != b":":
        digits += byte
    words = read(stream, int(digits)).decode("latin-1").split("\0")[:-1]
    read(stream, 1)
    pairs = list(zip(words[::2], words[1::2]))
    if pairs[0][0] != "CONTENT_LENGTH":
        raise ValueError("the length is not first")
    return pairs, read(stream, int(pairs[0][1]))


def simplify(pairs):
    kept = []
    for name, value in pairs:
        if name in OWN or name in NEVER or (name == "PATH_INFO" and not value):
            continue
        kept.append((name, "0" if name == "CONTENT_LENGTH" and not value else value))
    return sorted(set(kept))


class Backend:
    def __init__(self, kind):
        self.kind = kind
        self.received = []
        self.listener = socket.create_server(("127.0.0.1", BACKENDS[kind]), backlog=100)
        threading.Thread(target=self.accept, daemon=True).start()

    def accept(self):
        while True:
            connection, _ = self.listener.accept()
            threading.Thread(target=self.serve, args=(connection,), daemon=True).start()

    def serve(self, connection):
        with connection, connection.makefile("rb") as stream:
            try:
                if self.kind == "memcached":
                    while line := stream.readline():
                        self.received.append(line)
                        self.answer_command(connection, line.split()[1])
                    return
                pairs, body = {"fastcgi": read_fastcgi, "uwsgi": read_uwsgi, "scgi": read_scgi}[self.kind](stream)
                self.received.append((simplify(pairs), body if len(body) < 100 else f"{len(body)} bytes"))
                query = dict(pairs)["QUERY_STRING"]
                output = REPLIES.get(query.removeprefix("reply="), b"Content-Type: text/plain\r\n\r\nok")
                if self.kind == "fastcgi":
                    output = b"".join(struct.pack(">BBHHBB", 1, kind, 1, len(data), 0, 0) + data for kind, data in ((6, output), (6, b""), (3, bytes(8))))
                connection.sendall(output)
                connection.shutdown(socket.SHUT_WR)
                stream.read()
            except (OSError, ValueError, KeyError) as error:
                self.received.append(repr(error))

    @staticmethod
    def answer_command(connection, key):
        if b"none" in key:
            connection.sendall(b"END\r\n")
        else:
            connection.sendall(b"VALUE %s %d 5\r\nvalue\r\nEND\r\n" % (key, 2 if b"zip" in key else 0))


def main():
    options = argparse.ArgumentParser()
    options.add_argument("--nginx", required=True)
    options.add_argument("--files", required=True, help="the folder with fastcgi.conf, uwsgi_params and scgi_params of nginx")
    options.add_argument("--server", required=True)
    args = options.parse_args()
    backends = [Backend(kind) for kind in BACKENDS]
    failed = 0
    with tempfile.TemporaryDirectory() as folder:
        for name in ("n/logs", "o/logs", "root/dir"):
            os.makedirs(f"{folder}/{name}")
        for name in ("index.php", "dir/index.php", "cat.jpg"):
            open(f"{folder}/root/{name}", "w").close()
        # Relative names in an include are relative to the main file in both servers.
        for name in ("fastcgi.conf", "uwsgi_params", "scgi_params", "snippets/fastcgi-php.conf"):
            for own in ("n", "o"):
                os.makedirs(os.path.dirname(f"{folder}/{own}/{name}"), exist_ok=True)
                with open(f"{args.files}/{name}") as source, open(f"{folder}/{own}/{name}", "w") as target:
                    target.write(source.read())
        temp = " ".join(f"{t}_temp_path {folder}/n/{t};" for t in ("client_body", "proxy", "fastcgi", "uwsgi", "scgi"))
        common = {"root": f"{folder}/root"}
        with open(f"{folder}/n/nginx.conf", "w") as file:
            file.write(CONFIG % {**common, "main": f"daemon off; master_process off; pid {folder}/n/pid; error_log {folder}/n/logs/error.log;", "http": temp, "port": NGINX, "files": f"{folder}/n"})
        with open(f"{folder}/o/server.conf", "w") as file:
            file.write(CONFIG % {**common, "main": f"pid {folder}/o/pid; error_log {folder}/o/logs/error.log;", "http": "", "port": OURS, "files": f"{folder}/o"})
        servers = []
        try:
            servers.append(start([args.nginx, "-p", f"{folder}/n", "-c", f"{folder}/n/nginx.conf"], NGINX))
            servers.append(start([args.server, "-p", f"{folder}/o", "-c", f"{folder}/o/server.conf"], OURS))
            for name, data in CASES.items():
                results = []
                for port in (NGINX, OURS):
                    for backend in backends:
                        backend.received.clear()
                    response = simplify_response(send(port, data))
                    # Neither says anything about the application. Ours names the allowed methods with 405.
                    response = [r if isinstance(r, str) else (r[0], [h for h in r[1] if h[0] not in ("accept-ranges", "allow")], r[2]) for r in response]
                    results.append(([r for b in backends for r in b.received], response))
                same = results[0] == results[1]
                if same and name not in EXPECTED:
                    continue
                print(f"{'NO LONGER DIFFERENT' if same else 'intended' if name in EXPECTED else 'DIFFERENT'}  {name}" + (f": {EXPECTED[name]}" if name in EXPECTED else ""))
                failed += same or name not in EXPECTED
                for label, i in (("received", 0), ("answered", 1)):
                    if results[0][i] != results[1][i]:
                        print(f"    {label} nginx: {results[0][i]}\n    {label} ours:  {results[1][i]}")
        finally:
            for process in servers:
                process.terminate()
                process.wait()
    print(f"{len(CASES)} requests, {len(EXPECTED)} intended differences, {failed} problems")
    return failed > 0


if __name__ == "__main__":
    sys.exit(main())
