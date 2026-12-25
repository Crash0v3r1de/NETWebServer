#!/usr/bin/env python3
"""Compares NETWebServer with nginx as a reverse proxy. See README.md."""
import argparse
import os
import re
import socket
import subprocess
import sys
import tempfile
import threading
import time

BACKEND = 18080
NGINX = 18081
OURS = 18082

CONFIG = """
%(main)s
events { }
http {
    access_log off;
    %(http)s
    upstream app { server 127.0.0.1:%(backend)d; keepalive 8; }
    map $http_upgrade $connection_upgrade { default upgrade; '' ''; }
    server {
        listen 127.0.0.1:%(port)d;
        server_name shop.example;
        proxy_http_version 1.1;
        proxy_set_header Connection "";
        location / { proxy_pass http://app; }
        location /strip/ { proxy_pass http://app/; }
        location /to/ { proxy_pass http://app/new/base/; }
        location /noslash { proxy_pass http://app/x; }
        location ~ ^/re/(.*)$ { proxy_pass http://app/regex?p=$1; }
        location /rewrite/ { rewrite ^/rewrite/(.*)$ /done/$1 break; proxy_pass http://app; }
        location /args/ { rewrite ^/args/(\\w+)$ /q?id=$1 break; proxy_pass http://app; }
        location /raw/ { proxy_pass http://app$request_uri; }
        location /headers/ {
            proxy_set_header Host $host;
            proxy_set_header X-Real-IP $remote_addr;
            proxy_set_header X-Empty "";
            proxy_set_header X-Mixed "a-$request_method-b";
            proxy_set_header Connection "";
            proxy_pass http://app;
        }
        location /ws/ {
            proxy_set_header Upgrade $http_upgrade;
            proxy_set_header Connection $connection_upgrade;
            proxy_pass http://app;
        }
        location /hide/ { proxy_hide_header X-One; proxy_pass http://app; }
        location /errors/ { proxy_intercept_errors on; error_page 404 500 =200 /page; proxy_pass http://app; }
        location = /page { return 200 "own page"; }
        location /accel/ { proxy_pass http://app; }
        location /inside/ { internal; return 200 "inside $uri"; }
        location /body/ { client_max_body_size 1k; proxy_pass http://app; }
        location /method/ { proxy_method POST; proxy_set_body "x=$arg_x"; proxy_pass http://app; }
        location /redirect/ { proxy_redirect http://old.example/ /moved/; proxy_pass http://app; }
        location /dead/ { proxy_pass http://127.0.0.1:1; }
    }
}
"""


def request(target, headers=(), method="GET", body=b"", version="1.1", host="shop.example"):
    lines = [f"{method} {target} HTTP/{version}"]
    if host is not None:
        lines.append(f"Host: {host}")
    lines += headers
    return "\r\n".join(lines).encode("latin-1") + b"\r\n\r\n" + body


def chunked(*parts):
    return b"".join(b"%x\r\n%s\r\n" % (len(p), p) for p in parts) + b"0\r\n\r\n"


CLOSE = "Connection: close"
CASES = {
    "plain": request("/a/b?c=d&e", [CLOSE, "Accept: */*", "User-Agent: test", "Cookie: a=b; c=d"]),
    "encoded path": request("/a%20b%2Fc%3Fd/%41?x=%20+", [CLOSE]),
    "utf-8 path": request("/%C3%A4/x", [CLOSE]),
    "dots": request("/a/./b/../c", [CLOSE]),
    "encoded dots": request("/a/%2e%2e/c", [CLOSE]),
    "dots above the root": request("/../x", [CLOSE]),
    "double slash": request("/a//b", [CLOSE]),
    "empty query": request("/a?", [CLOSE]),
    "question marks": request("/a?b?c", [CLOSE]),
    "strip prefix": request("/strip/x/y?q=1", [CLOSE]),
    "strip prefix encoded": request("/strip/x%20y%25z", [CLOSE]),
    "strip encoded slash": request("/strip/x%2Fy", [CLOSE]),
    "replace prefix": request("/to/x?q", [CLOSE]),
    "replace without slash": request("/noslash/abc", [CLOSE]),
    "regex": request("/re/one", [CLOSE]),
    "rewrite": request("/rewrite/a%20b?c=d", [CLOSE]),
    "rewrite with arguments": request("/args/42?old=1", [CLOSE]),
    "raw uri": request("/raw/a%2Fb/../c?x", [CLOSE]),
    "set headers": request("/headers/", [CLOSE, "X-Real-IP: 6.6.6.6", "X-Empty: x"]),
    "hop-by-hop": request("/", ["Connection: close, X-Secret", "X-Secret: 1", "Keep-Alive: 5", "TE: trailers", "Upgrade: foo"]),
    "underscore header": request("/", [CLOSE, "X_Under: 1"]),
    "header with a dot": request("/", [CLOSE, "X.Dot: 1"]),
    "empty header": request("/", [CLOSE, "X-Nothing:"]),
    "repeated header": request("/", [CLOSE, "X-A: 1", "X-A: 2"]),
    "forged forwarding": request("/", [CLOSE, "X-Forwarded-For: 6.6.6.6"]),
    "proxy header": request("/", [CLOSE, "Proxy: http://evil"]),
    "head": request("/", [CLOSE], "HEAD"),
    "http 1.0": request("/", [], version="1.0"),
    "absolute target": request("http://shop.example/abs", [CLOSE]),
    "post": request("/", [CLOSE, "Content-Length: 5"], "POST", b"hello"),
    "post without a body": request("/", [CLOSE, "Content-Length: 0"], "POST"),
    "put chunked": request("/", [CLOSE, "Transfer-Encoding: chunked"], "PUT", chunked(b"hello", b" world")),
    "large body": request("/", [CLOSE, "Content-Length: 100000"], "POST", b"x" * 100000),
    "too large": request("/body/", [CLOSE, "Content-Length: 5000"], "POST", b"x" * 5000),
    "too large chunked": request("/body/", [CLOSE, "Transfer-Encoding: chunked"], "POST", chunked(b"x" * 5000)),
    "expect": request("/", [CLOSE, "Expect: 100-continue", "Content-Length: 2"], "POST", b"ab"),
    "custom method": request("/", [CLOSE], "PURGE"),
    "method and body": request("/method/?x=1", [CLOSE]),
    "pipelined": request("/1") + request("/2", ["Content-Length: 3"], "POST", b"abc") + request("/3", [CLOSE]),
    # Responses
    "chunked response": request("/reply/chunked", [CLOSE]),
    "response until close": request("/reply/close", [CLOSE]),
    "no content": request("/reply/204", [CLOSE]),
    "not modified": request("/reply/304", [CLOSE]),
    "early hints": request("/reply/103", [CLOSE]),
    "hidden headers": request("/hide/reply/headers", [CLOSE]),
    "own error page": request("/errors/reply/404", [CLOSE]),
    "error without a page": request("/errors/reply/403", [CLOSE]),
    "accel redirect": request("/accel/reply/accel", [CLOSE]),
    "redirect": request("/redirect/reply/redirect", [CLOSE]),
    "default redirect": request("/to/reply/base", [CLOSE]),
    "two lengths": request("/reply/two-lengths", [CLOSE]),
    "length and chunked": request("/reply/both", [CLOSE]),
    "folded header": request("/reply/fold", [CLOSE]),
    "not http": request("/reply/garbage", [CLOSE]),
    "closed at once": request("/reply/nothing", [CLOSE]),
    "null byte": request("/reply/null", [CLOSE]),
    "status 999": request("/reply/999", [CLOSE]),
    "nobody listens": request("/dead/", [CLOSE]),
    "websocket": request("/ws/", ["Connection: Upgrade", "Upgrade: websocket"]) + b"ping",
    "h2c": request("/ws/", ["Connection: Upgrade, HTTP2-Settings", "Upgrade: h2c", "HTTP2-Settings: AAMAAABkAAQAoAAAAAIAAAAA"]),
    # Smuggling
    "cl.te": request("/", ["Content-Length: 6", "Transfer-Encoding: chunked"], "POST", b"0\r\n\r\nG" + request("/evil", [CLOSE])),
    "te.cl": request("/", ["Transfer-Encoding: chunked", "Content-Length: 4"], "POST", chunked(request("/evil"))),
    "te.te": request("/", ["Transfer-Encoding: chunked", "Transfer-Encoding: x"], "POST", chunked(b"a")),
    "te with a tab": request("/", [CLOSE, "Transfer-Encoding:\tchunked"], "POST", chunked(b"a")),
    "te with a vertical tab": request("/", ["Transfer-Encoding:\x0bchunked"], "POST", chunked(b"a")),
    "te xchunked": request("/", ["Transfer-Encoding: xchunked"], "POST", chunked(b"a")),
    "te space before colon": request("/", ["Transfer-Encoding : chunked"], "POST", chunked(b"a")),
    "te in http 1.0": request("/", ["Transfer-Encoding: chunked"], "POST", chunked(b"a"), version="1.0"),
    "folded te": request("/", ["X: x", " Transfer-Encoding: chunked"], "POST", chunked(b"a")),
    "bare lf": b"POST / HTTP/1.1\r\nHost: shop.example\r\nX: y\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n" + chunked(b"a"),
    "bare cr": request("/", [CLOSE, "X: a\rContent-Length: 5"]),
    "two lengths in the request": request("/", ["Content-Length: 5", "Content-Length: 0"], "POST", b"hello"),
    "same length twice": request("/", ["Content-Length: 5", "Content-Length: 5"], "POST", b"hello"),
    "length with a plus": request("/", ["Content-Length: +5"], "POST", b"hello"),
    "length list": request("/", ["Content-Length: 5, 5"], "POST", b"hello"),
    "chunk size with 0x": request("/", [CLOSE, "Transfer-Encoding: chunked"], "POST", b"0x5\r\nhello\r\n0\r\n\r\n"),
    "chunk extension": request("/", [CLOSE, "Transfer-Encoding: chunked"], "POST", b"5;a=b\r\nhello\r\n0\r\n\r\n"),
    "chunk with bare lf": request("/", [CLOSE, "Transfer-Encoding: chunked"], "POST", b"5\nhello\r\n0\r\n\r\n"),
    "chunk too long": request("/", [CLOSE, "Transfer-Encoding: chunked"], "POST", b"5\r\nhelloXX\r\n0\r\n\r\n"),
    "trailers": request("/", [CLOSE, "Transfer-Encoding: chunked"], "POST", b"1\r\na\r\n0\r\nContent-Length: 9\r\n\r\n"),
    "two hosts": request("/", [CLOSE, "Host: evil.example"]),
    "no host": request("/", [CLOSE], host=None),
    "space in the target": request("/a b", [CLOSE]),
    "null in the path": request("/a%00b", [CLOSE]),
    "encoded line end": request("/strip/a%0d%0aX:%201", [CLOSE]),
    "encoded line end in a query": request("/re/a%0d%0aX:%201", [CLOSE]),
}

# Intended differences and their reasons.
EXPECTED = {
    "dots": "the path goes out as the rules have checked it",
    "encoded dots": "the path goes out as the rules have checked it",
    "double slash": "the path goes out as the rules have checked it",
    "hop-by-hop": "headers named by Connection are for this connection only (RFC 9110, 7.6.1)",
    "forged forwarding": "claims about the client are believed only from trusted proxies",
    "proxy header": "some programs take it as a setting (CVE-2016-5385)",
    "early hints": "nginx 1.24 does not know responses that come before the real one",
    "redirect": "a relative address does not repeat the client's Host",
    "default redirect": "a relative address does not repeat the client's Host",
    "not http": "nginx passes it on as if it were HTTP/0.9",
    "h2c": "it would let requests pass that nobody here ever sees",
    "te with a tab": "a tab is allowed there, and the body gets new framing",
    "te with a vertical tab": "only another number: both refuse it",
    "bare lf": "a line feed alone does not end a line",
    "chunk with bare lf": "a line feed alone does not end a line",
    "encoded line end": "line ends in a path are refused",
    "encoded line end in a query": "line ends in a path are refused",
}


REPLIES = {
    "chunked": b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n" + chunked(b"hello", b"!"),
    "close": b"HTTP/1.1 200 OK\r\nConnection: close\r\n\r\nuntil the end",
    "204": b"HTTP/1.1 204 No Content\r\n\r\n",
    "304": b"HTTP/1.1 304 Not Modified\r\nETag: \"x\"\r\n\r\n",
    "103": b"HTTP/1.1 103 Early Hints\r\nLink: x\r\n\r\nHTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok",
    "headers": b"HTTP/1.1 200 OK\r\nX-One: 1\r\nX-Two: 2\r\nServer: hidden\r\nX-Accel-Expires: 1\r\nSet-Cookie: a\r\nSet-Cookie: b\r\nContent-Length: 0\r\n\r\n",
    "404": b"HTTP/1.1 404 No\r\nContent-Length: 6\r\n\r\ntheirs",
    "403": b"HTTP/1.1 403 No\r\nContent-Length: 6\r\n\r\ntheirs",
    "accel": b"HTTP/1.1 200 OK\r\nX-Accel-Redirect: /inside/a%20b\r\nContent-Length: 2\r\n\r\nno",
    "redirect": b"HTTP/1.1 302 Found\r\nLocation: http://old.example/x\r\nContent-Length: 0\r\n\r\n",
    "base": b"HTTP/1.1 302 Found\r\nLocation: http://app/new/base/y\r\nContent-Length: 0\r\n\r\n",
    "two-lengths": b"HTTP/1.1 200 OK\r\nContent-Length: 5\r\nContent-Length: 6\r\n\r\nhello!",
    "both": b"HTTP/1.1 200 OK\r\nContent-Length: 5\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n",
    "fold": b"HTTP/1.1 200 OK\r\nX-A: b\r\n c\r\nContent-Length: 0\r\n\r\n",
    "garbage": b"hello\r\n\r\n",
    "nothing": b"",
    "null": b"HTTP/1.1 200 OK\r\nX-A: b\0c\r\nContent-Length: 0\r\n\r\n",
    "999": b"HTTP/1.1 999 Odd\r\nContent-Length: 0\r\n\r\n",
}
CLOSING = {"close", "garbage", "nothing", "two-lengths", "both", "fold", "null"}


class Backend:
    """Records requests as they arrive and answers by their path."""

    def __init__(self):
        self.received = []
        self.listener = socket.create_server(("127.0.0.1", BACKEND), backlog=100)
        threading.Thread(target=self.accept, daemon=True).start()

    def accept(self):
        while True:
            connection, _ = self.listener.accept()
            threading.Thread(target=self.serve, args=(connection,), daemon=True).start()

    def serve(self, connection):
        try:
            with connection, connection.makefile("rb") as stream:
                while self.answer(connection, stream):
                    pass
        except (OSError, ValueError):
            pass

    def answer(self, connection, stream):
        line = stream.readline()
        if not line:
            return False
        headers = []
        while (header := stream.readline()) not in (b"\r\n", b""):
            headers.append(header.rstrip(b"\r\n").decode("latin-1"))
        fields = {h.split(":", 1)[0].lower(): h.split(":", 1)[1].strip() for h in headers}
        body = b""
        if fields.get("transfer-encoding") == "chunked":
            while size := int(stream.readline(), 16):
                body += stream.read(size)
                stream.readline()
            stream.readline()
        elif "content-length" in fields:
            body = stream.read(int(fields["content-length"]))
        self.received.append((line.decode("latin-1").strip(), headers, body))
        if fields.get("upgrade", "").lower() == "websocket":
            connection.sendall(b"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: upgrade\r\n\r\n")
            connection.sendall(b"pong:" + stream.read(4))
            return False
        name = line.split()[1].decode("latin-1").split("?")[0].rsplit("/", 1)[-1] if b"/reply/" in line else None
        if name in REPLIES:
            connection.sendall(REPLIES[name])
            return name not in CLOSING
        connection.sendall(b"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\n\r\n" + (b"" if line.startswith(b"HEAD") else b"ok"))
        return True


def send(port, data):
    """Returns everything until the server closes, or nothing comes for a while."""
    with socket.create_connection(("127.0.0.1", port)) as client:
        client.settimeout(1.5)
        result = b""
        try:
            client.sendall(data)
            while part := client.recv(65536):
                result += part
        except (OSError, TimeoutError):
            pass
        return result


def simplify_request(received):
    line, headers, body = received
    kept = []
    for header in headers:
        name = header.split(":", 1)[0].lower()
        # Ours always tells about the client. Where nginx was not told to, that is no difference.
        if name in ("x-forwarded-proto", "x-forwarded-host") or header == "X-Forwarded-For: 127.0.0.1":
            continue
        kept.append(re.sub(r"^[^:]+: *", name + ": ", header))
    return line, sorted(kept), body if len(body) < 100 else f"{len(body)} bytes"


def simplify_response(data):
    """Status, headers that matter, and the body without its framing, for every response in the data."""
    result = []
    while data:
        head, end, rest = data.partition(b"\r\n\r\n")
        lines = head.decode("latin-1").split("\r\n")
        if not end or not lines[0].startswith("HTTP/"):
            result.append(f"data {data[:60]!r}")
            break
        status = int(lines[0].split()[1])
        headers = [(h.split(":", 1)[0].lower(), h.split(":", 1)[1].strip()) for h in lines[1:]]
        fields = dict(headers)
        body = rest
        data = b""
        if status == 100:
            data = rest
            continue
        if fields.get("transfer-encoding") == "chunked":
            body = b""
            while match := re.match(rb"([0-9a-f]+)\r\n", rest):
                size = int(match[1], 16)
                body += rest[match.end():match.end() + size]
                rest = rest[match.end() + size + 2:]
                if size == 0:
                    break
            data = rest
        elif "content-length" in fields and status not in (204, 304):
            length = int(fields["content-length"])
            body, data = rest[:length], rest[length:]
        if status >= 400 and b"<html>" in body:
            body = b"error page"
        ignored = ("server", "date", "connection", "content-length", "transfer-encoding", "content-type", "x-content-type-options")
        result.append((status, sorted(h for h in headers if h[0] not in ignored), bytes(body)))
    return result


def start(command, port):
    process = subprocess.Popen(command, stdout=subprocess.DEVNULL, stderr=subprocess.STDOUT)
    for _ in range(100):
        try:
            socket.create_connection(("127.0.0.1", port)).close()
            return process
        except OSError:
            time.sleep(0.1)
    process.terminate()
    raise SystemExit(f"{command[0]} did not start")


def main():
    options = argparse.ArgumentParser()
    options.add_argument("--nginx", required=True)
    options.add_argument("--server", required=True)
    args = options.parse_args()
    backend = Backend()
    failed = 0
    with tempfile.TemporaryDirectory() as folder:
        for name in ("n", "o"):
            os.makedirs(f"{folder}/{name}/logs")
        temp = " ".join(f"{t}_temp_path {folder}/n/{t};" for t in ("client_body", "proxy", "fastcgi", "uwsgi", "scgi"))
        with open(f"{folder}/n/nginx.conf", "w") as file:
            file.write(CONFIG % {"main": f"daemon off; master_process off; pid {folder}/n/pid; error_log {folder}/n/logs/error.log;", "http": temp, "backend": BACKEND, "port": NGINX})
        with open(f"{folder}/o/server.conf", "w") as file:
            file.write(CONFIG % {"main": f"pid {folder}/o/pid; error_log {folder}/o/logs/error.log;", "http": "", "backend": BACKEND, "port": OURS})
        servers = []
        try:
            servers.append(start([args.nginx, "-p", f"{folder}/n", "-c", f"{folder}/n/nginx.conf"], NGINX))
            servers.append(start([args.server, "-p", f"{folder}/o", "-c", f"{folder}/o/server.conf"], OURS))
            for name, data in CASES.items():
                results = []
                for port in (NGINX, OURS):
                    backend.received.clear()
                    response = simplify_response(send(port, data))
                    results.append(([simplify_request(r) for r in backend.received], response))
                same = results[0] == results[1]
                if same and name not in EXPECTED:
                    continue
                if same:
                    print(f"NO LONGER DIFFERENT  {name}")
                    failed += 1
                    continue
                print(f"{'intended' if name in EXPECTED else 'DIFFERENT'}  {name}" + (f": {EXPECTED[name]}" if name in EXPECTED else ""))
                failed += name not in EXPECTED
                for label, nginx, ours in (("received", results[0][0], results[1][0]), ("answered", results[0][1], results[1][1])):
                    if nginx != ours:
                        print(f"    {label} nginx: {nginx}\n    {label} ours:  {ours}")
        finally:
            for process in servers:
                process.terminate()
                process.wait()
    print(f"{len(CASES)} requests, {len(EXPECTED)} intended differences, {failed} problems")
    return failed > 0


if __name__ == "__main__":
    sys.exit(main())
