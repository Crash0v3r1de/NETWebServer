#!/usr/bin/env python3
"""Kills the server again and again while it fills its cache, and checks that no wrong response ever comes out. See README.md."""
import argparse
import hashlib
import http.server
import os
import random
import re
import socket
import subprocess
import sys
import tempfile
import threading
import time

CONFIG = """
error_log logs/error.log;
http {
    access_log off;
    proxy_cache_path cache levels=1:2 keys_zone=main:4m max_size=200m;
    server {
        listen 127.0.0.1:%d;
        add_header X-Cache $upstream_cache_status;
        location / { proxy_pass http://127.0.0.1:%d; proxy_cache main; }
    }
}
"""


def body_of(path):
    """The same bytes for the same path, of a size between 0 and 600 KB."""
    seed = hashlib.sha256(path.encode()).digest()
    size = random.Random(seed).choice([0, 100, 5_000, 60_000, 70_000, 250_000, 600_000])
    return (seed * (size // 32 + 1))[:size]


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def do_GET(self):
        body = body_of(self.path)
        self.send_response(200)
        self.send_header("Cache-Control", "max-age=100000")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_message(self, *_):
        pass


class Backend(http.server.ThreadingHTTPServer):
    def handle_error(self, *_):
        """The server is killed all the time, so broken connections are normal."""


def free_port():
    with socket.create_server(("127.0.0.1", 0)) as s:
        return s.getsockname()[1]


def ask(port, path):
    """Returns the state of the cache and the body, or None if the connection broke."""
    try:
        with socket.create_connection(("127.0.0.1", port), timeout=20) as client:
            client.sendall(f"GET {path} HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n".encode())
            data = b""
            while part := client.recv(1 << 18):
                data += part
    except OSError:
        return None
    head, end, body = data.partition(b"\r\n\r\n")
    length = re.search(rb"Content-Length: (\d+)", head)
    if not end or not length or int(length[1]) != len(body) or b" 200 " not in head.split(b"\r\n")[0]:
        return None
    return re.search(rb"X-Cache: (\w+)", head)[1].decode(), body


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True)
    parser.add_argument("--rounds", type=int, default=30)
    parser.add_argument("--clients", type=int, default=16)
    options = parser.parse_args()
    backend = Backend(("127.0.0.1", 0), Handler)
    threading.Thread(target=backend.serve_forever, daemon=True).start()
    wrong, hits, answers, damaged = [], 0, 0, 0
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as folder:
        for name in ("conf", "logs"):
            os.mkdir(os.path.join(folder, name))
        port = free_port()
        with open(os.path.join(folder, "conf", "netwebserver.conf"), "w", encoding="utf-8") as f:
            f.write(CONFIG % (port, backend.server_port))
        for round_number in range(options.rounds):
            process = subprocess.Popen([os.path.abspath(options.server), "-p", folder], stderr=subprocess.DEVNULL)
            deadline = time.time() + 10
            while ask(port, "/start") is None and time.time() < deadline:
                time.sleep(0.05)
            stop = threading.Event()

            def client(number):
                nonlocal hits, answers
                choice = random.Random(round_number * 1000 + number)
                while not stop.is_set():
                    path = f"/{choice.randrange(400 + 100 * round_number)}"
                    if (answer := ask(port, path)) is not None:
                        answers += 1
                        hits += answer[0] == "HIT"
                        if answer[1] != body_of(path):
                            wrong.append((round_number, path, answer[0], len(answer[1])))

            threads = [threading.Thread(target=client, args=(n,)) for n in range(options.clients)]
            for thread in threads:
                thread.start()
            time.sleep(random.uniform(0.5, 2.5))
            if process.poll() is not None:
                sys.exit(f"the server ended by itself in round {round_number} with {process.returncode}")
            process.kill()
            process.wait()
            stop.set()
            for thread in threads:
                thread.join()
        with open(os.path.join(folder, "logs", "error.log"), encoding="utf-8") as f:
            damaged = f.read().count("E4020")
    print(f"{options.rounds} crashes, {answers} answers, {hits} from the cache, {damaged} damaged files found and deleted, {len(wrong)} WRONG answers")
    for one in wrong[:20]:
        print("   ", *one)
    sys.exit(bool(wrong) or hits == 0)


main()
