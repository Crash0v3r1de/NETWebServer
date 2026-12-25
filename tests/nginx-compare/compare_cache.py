#!/usr/bin/env python3
"""Compares what NETWebServer and nginx store, and what they answer from the cache. See README.md."""
import argparse
import os
import re
import socket
import subprocess
import sys
import tempfile
import threading
import time

NGINX = 18091
OURS = 18092
BACKEND = {NGINX: 18093, OURS: 18094}

CONFIG = """
%(main)s
events { }
http {
    access_log off;
    proxy_cache_path %(root)s/cache levels=1:2 keys_zone=main:1m max_size=50m inactive=10m;
    server {
        listen 127.0.0.1:%(port)d;
        proxy_http_version 1.1;
        proxy_set_header Connection "";
        add_header X-Cache "$upstream_cache_status" always;
        proxy_cache main;
        proxy_cache_key "$host$request_uri";
        location / { proxy_pass http://127.0.0.1:%(backend)d; }
        location /valid/ { proxy_cache_valid 200 1m; proxy_cache_valid 404 1m; proxy_pass http://127.0.0.1:%(backend)d; }
        location /any/ { proxy_cache_valid any 1m; proxy_pass http://127.0.0.1:%(backend)d; }
        location /ignore/ { proxy_ignore_headers Cache-Control Expires Set-Cookie Vary; proxy_cache_valid 1m; proxy_pass http://127.0.0.1:%(backend)d; }
        location /uses/ { proxy_cache_min_uses 3; proxy_pass http://127.0.0.1:%(backend)d; }
        location /bypass/ { proxy_cache_bypass $arg_new; proxy_pass http://127.0.0.1:%(backend)d; }
        location /nostore/ { proxy_no_cache $arg_secret; proxy_cache_key $uri; proxy_pass http://127.0.0.1:%(backend)d; }
        location /stale/ { proxy_cache_use_stale error timeout http_500 http_404; proxy_next_upstream off; proxy_pass http://127.0.0.1:%(backend)d; }
        location /again/ { proxy_cache_revalidate on; proxy_pass http://127.0.0.1:%(backend)d; }
        location /hide/ { proxy_hide_header X-One; proxy_pass http://127.0.0.1:%(backend)d; }
        location /errors/ { proxy_intercept_errors on; error_page 404 /page; proxy_pass http://127.0.0.1:%(backend)d; }
        location = /page { return 200 "own page"; }
        location /off/ { proxy_cache off; proxy_pass http://127.0.0.1:%(backend)d; }
        location /key/ { proxy_cache_key "$host$uri"; proxy_pass http://127.0.0.1:%(backend)d; }
    }
}
"""

AGE = ["Cache-Control: max-age=100"]
SHORT = ["Cache-Control: max-age=1"]
FAIL = "fail"

# What the backend answers to the first, second ... request. The last one is repeated.
# Each answer is a status and headers. The body has the number of the request.
# Then the requests: a target or (method, target, headers), or a number of seconds to wait.
CASES = {
    "nothing said": ([(200, [])], ["/", "/"]),
    "max-age": ([(200, AGE)], ["/", "/", "/?x"]),
    "s-maxage": ([(200, ["Cache-Control: s-maxage=100, max-age=0"])], ["/", "/"]),
    "s-maxage zero": ([(200, ["Cache-Control: max-age=100, s-maxage=0"])], ["/", "/"]),
    "no-store": ([(200, ["Cache-Control: no-store"])], ["/", "/"]),
    "no-cache": ([(200, ["Cache-Control: no-cache"])], ["/", "/"]),
    "private": ([(200, ["Cache-Control: private, max-age=100"])], ["/", "/"]),
    "max-age zero": ([(200, ["Cache-Control: max-age=0"])], ["/", "/"]),
    "broken max-age": ([(200, ["Cache-Control: max-age=abc"])], ["/", "/"]),
    "expires later": ([(200, ["Expires: Thu, 31 Dec 2099 00:00:00 GMT"])], ["/", "/"]),
    "expires in the past": ([(200, ["Expires: Thu, 01 Jan 1970 00:00:00 GMT"])], ["/", "/"]),
    "expires broken": ([(200, ["Expires: 0"])], ["/", "/"]),
    "expires against max-age": ([(200, ["Expires: Thu, 01 Jan 1970 00:00:00 GMT", "Cache-Control: max-age=100"])], ["/", "/"]),
    "accel-expires": ([(200, ["X-Accel-Expires: 100", "Cache-Control: no-store"])], ["/", "/"]),
    "accel-expires zero": ([(200, ["X-Accel-Expires: 0", "Cache-Control: max-age=100"])], ["/", "/"]),
    "accel-expires at": ([(200, ["X-Accel-Expires: @4070908800"])], ["/", "/"]),
    "cookie": ([(200, AGE + ["Set-Cookie: a=b"])], ["/", "/"]),
    "vary star": ([(200, AGE + ["Vary: *"])], ["/", "/"]),
    "vary": ([(200, AGE + ["Vary: Accept-Language"])], [("GET", "/", ["Accept-Language: de"]), ("GET", "/", ["Accept-Language: en"]), ("GET", "/", ["Accept-Language: en"])]),
    "404 not configured": ([(404, [])], ["/valid2", "/valid2"]),
    "200 configured": ([(200, [])], ["/valid/", "/valid/"]),
    "404 configured": ([(404, [])], ["/valid/", "/valid/"]),
    "500 configured": ([(500, [])], ["/valid/", "/valid/"]),
    "any": ([(500, [])], ["/any/", "/any/"]),
    "header before configuration": ([(200, ["Cache-Control: no-store"])], ["/valid/", "/valid/"]),
    "redirect": ([(301, AGE + ["Location: /else"])], ["/", "/"]),
    "ignored headers": ([(200, ["Cache-Control: no-store", "Expires: 0", "Vary: *"])], ["/ignore/", "/ignore/"]),
    "ignored cookie": ([(200, ["Set-Cookie: a=b"])], ["/ignore/", "/ignore/"]),
    "min uses": ([(200, AGE)], ["/uses/"] * 4),
    "bypass": ([(200, AGE)], ["/bypass/", "/bypass/?new=1", "/bypass/?new=1", "/bypass/?new=0", "/bypass/?new=0"]),
    "no cache": ([(200, AGE)], ["/nostore/?secret=1", "/nostore/", "/nostore/"]),
    "head first": ([(200, AGE)], [("HEAD", "/", []), "/", ("HEAD", "/", [])]),
    "post": ([(200, AGE)], [("POST", "/", ["Content-Length: 0"]), "/", "/"]),
    "post after get": ([(200, AGE)], ["/", ("POST", "/", ["Content-Length: 0"]), "/"]),
    "authorization": ([(200, AGE)], [("GET", "/", ["Authorization: Basic x"]), "/"]),
    "hit with range": ([(200, AGE)], ["/", ("GET", "/", ["Range: bytes=1-2"]), ("GET", "/", ["Range: bytes=900-"])]),
    "miss with range": ([(200, AGE)], [("GET", "/", ["Range: bytes=1-2"]), "/"]),
    "hit with condition": ([(200, AGE + ['ETag: "a"'])], ["/", ("GET", "/", ['If-None-Match: "a"']), ("GET", "/", ['If-None-Match: "b"'])]),
    "miss with condition": ([(200, AGE + ['ETag: "a"'])], [("GET", "/", ['If-None-Match: "a"']), "/"]),
    "hit with date": ([(200, AGE + ["Last-Modified: Thu, 01 Jan 2026 00:00:00 GMT"])], ["/", ("GET", "/", ["If-Modified-Since: Thu, 01 Jan 2026 00:00:00 GMT"])]),
    "expired": ([(200, SHORT)], ["/", 2.1, "/", "/"]),
    "stale on 500": ([(200, SHORT), (500, [])], ["/stale/", 2.1, "/stale/"]),
    "stale on 404": ([(200, SHORT), (404, [])], ["/stale/", 2.1, "/stale/"]),
    "stale on 503": ([(200, SHORT), (503, [])], ["/stale/", 2.1, "/stale/"]),
    "stale on failure": ([(200, SHORT), (FAIL, [])], ["/stale/", 2.1, "/stale/"]),
    "no stale on failure": ([(200, SHORT), (FAIL, [])], ["/", 2.1, "/"]),
    "stale-if-error": ([(200, ["Cache-Control: max-age=1, stale-if-error=100"]), (500, [])], ["/", 2.1, "/"]),
    "stale-while-revalidate": ([(200, ["Cache-Control: max-age=2, stale-while-revalidate=100"])], ["/", 3.1, "/", 0.3, "/"]),
    "revalidate": ([(200, SHORT + ['ETag: "a"']), (304, AGE)], ["/again/", 2.1, "/again/", "/again/"]),
    "revalidate, changed": ([(200, SHORT + ['ETag: "a"']), (200, AGE + ['ETag: "b"'])], ["/again/", 2.1, "/again/", "/again/"]),
    "headers": ([(200, AGE + ["X-One: 1", "X-Two: 2", "X-Two: 3", "Connection: X-Three", "X-Three: 1"])], ["/hide/", "/hide/"]),
    "error page": ([(404, AGE)], ["/errors/", "/errors/"]),
    "cache off": ([(200, AGE)], ["/off/", "/off/"]),
    "key without query": ([(200, AGE)], ["/key/?a", "/key/?b"]),
    "accel buffering": ([(200, AGE + ["X-Accel-Buffering: no"])], ["/", "/"]),
}

# Differences that are intended, with the reason.
EXPECTED = {
    "authorization": "RFC 9111, 3.5: the answer to a request with a password is only for others if it is marked as public",
    "post after get": "RFC 9111, 4.4: a request that changes something deletes the stored response",
    "miss with range": "as for a hit, the range is taken from the response that is being stored",
    "hit with range": "RFC 9110, 14.2: nginx sends everything, unless the server behind it offers ranges",
    "ignored cookie": "a cookie is for one client, so it is never stored, also if the configuration says to ignore it",
    "revalidate": "RFC 9111, 4.3.4: headers of a 304 replace the stored ones",
    "headers": "RFC 9110, 7.6.1: headers that Connection names must not be passed on",
    "stale-if-error": "RFC 5861: the header is enough",
    "stale-while-revalidate": "RFC 5861: the header is enough; nginx also needs proxy_cache_background_update",
    "stale on failure": "a request on a connection that was open already is sent once more if the server closes it",
    "no stale on failure": "the same",
}


class Backend:
    def __init__(self, port):
        self.answers, self.seen = [], []
        self.lock = threading.Lock()
        self.socket = socket.create_server(("127.0.0.1", port), backlog=100)
        threading.Thread(target=self.accept, daemon=True).start()

    def begin(self, answers):
        with self.lock:
            self.answers, self.seen = answers, []

    def accept(self):
        while True:
            client, _ = self.socket.accept()
            threading.Thread(target=self.serve, args=(client,), daemon=True).start()

    def serve(self, client):
        data = b""
        with client:
            while True:
                while b"\r\n\r\n" not in data:
                    part = client.recv(65536)
                    if not part:
                        return
                    data += part
                head, data = data.split(b"\r\n\r\n", 1)
                text = head.decode("latin-1")
                with self.lock:
                    conditions = re.findall(r"\n(If-[^:]*|Range): ([^\r]*)", text)
                    self.seen.append(" ".join([text.split(" ", 1)[0]] + [f"{n}={v}" for n, v in conditions]))
                    number = len(self.seen)
                    status, headers = self.answers[min(number, len(self.answers)) - 1]
                if status == FAIL:
                    return
                body = b"" if status == 304 else b"answer %d" % number
                lines = [f"HTTP/1.1 {status} X"] + headers + ([] if status == 304 else [f"Content-Length: {len(body)}"])
                client.sendall("\r\n".join(lines).encode() + b"\r\n\r\n" + (b"" if text.startswith("HEAD") else body))


def ask(port, case, step):
    method, target, headers = ("GET", step, []) if isinstance(step, str) else step
    # Every case has a host of its own, and so a part of the cache.
    host = re.sub("[^a-z0-9]+", "-", case.lower())
    lines = [f"{method} {target} HTTP/1.1", f"Host: {host}", "Connection: close"] + headers
    with socket.create_connection(("127.0.0.1", port), timeout=10) as client:
        client.sendall("\r\n".join(lines).encode() + b"\r\n\r\n")
        data = b""
        while part := client.recv(65536):
            data += part
    head, _, body = data.partition(b"\r\n\r\n")
    status = head.split(b" ")[1].decode()
    fields = dict(re.findall(r"\n([^:]+): ([^\r]*)", head.decode("latin-1")))
    kept = [f"{n}={v}" for n, v in sorted(re.findall(r"\n((?:X|ETag|Location|Set-Cookie|Content-Range|Vary|Expires|Cache-Control)[^:]*): ([^\r]*)", head.decode("latin-1"))) if n != "X-Cache"]
    shown = "page" if b"<html" in body else body.decode("latin-1")
    return f"{status} {fields.get('X-Cache', '-') or '-'} \"{shown}\" {' '.join(kept)}".strip()


def run(port, backend, case):
    answers, steps = CASES[case]
    backend.begin(answers)
    result = []
    for step in steps:
        if isinstance(step, (int, float)):
            time.sleep(step)
        else:
            result.append(ask(port, case, step))
    time.sleep(0.05)
    return result + ["backend: " + ", ".join(backend.seen)]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--nginx", required=True)
    parser.add_argument("--server", required=True)
    parser.add_argument("--only")
    options = parser.parse_args()
    backends = {port: Backend(BACKEND[port]) for port in BACKEND}
    processes = []
    problems = 0
    with tempfile.TemporaryDirectory() as root:
        for port, program in ((NGINX, options.nginx), (OURS, options.server)):
            folder = os.path.join(root, str(port))
            os.makedirs(os.path.join(folder, "logs"))
            os.makedirs(os.path.join(folder, "tmp"))
            is_nginx = port == NGINX
            main = f"daemon off; pid {folder}/pid; error_log {folder}/logs/error.log;" if is_nginx else f"error_log {folder}/logs/error.log;"
            text = CONFIG % {"main": main, "root": folder, "port": port, "backend": BACKEND[port]}
            if is_nginx:
                paths = "".join(f"{n}_temp_path {folder}/tmp/{n};" for n in ("client_body", "proxy", "fastcgi", "uwsgi", "scgi"))
                text = text.replace("http {", "http { " + paths, 1)
            path = os.path.join(folder, "server.conf")
            with open(path, "w", encoding="utf-8") as f:
                f.write(text)
            processes.append(subprocess.Popen([program, "-p", folder, "-c", path], stderr=subprocess.DEVNULL))
        time.sleep(1.5)
        try:
            for case in CASES:
                if options.only and options.only != case:
                    continue
                theirs, ours = (run(port, backends[port], case) for port in (NGINX, OURS))
                if theirs == ours:
                    if case in EXPECTED:
                        problems += 1
                        print(f"[no difference any more] {case}")
                    continue
                known = case in EXPECTED
                problems += not known
                print(f"[{'intended' if known else 'DIFFERENT'}] {case}" + (f": {EXPECTED[case]}" if known else ""))
                for a, b in zip(theirs, ours):
                    if a != b:
                        print(f"    nginx {a}\n    ours  {b}")
        finally:
            for process in processes:
                process.terminate()
                process.wait(10)
    print(f"{len(CASES)} cases, {problems} problems")
    sys.exit(problems != 0)


main()
