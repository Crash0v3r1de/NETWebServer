#!/usr/bin/env python3
"""Compares which server NETWebServer and nginx choose for the same requests. See README.md."""
import argparse
import json
import os
import random
import re
import socket
import subprocess
import sys
import tempfile
import threading
import time

NGINX = 18081
OURS = 18082
FIRST = 18101
LAST = 18108
DEAD = {18107, 18108}


def server(port, **options):
    return {"port": port, **options}


def requests(count, **more):
    return [dict(more) for _ in range(count)]


def keys(count):
    return [{"key": f"/item/{i}?id={i * 7919 % 1009}"} for i in range(count)]


def addresses(count):
    rng = random.Random(4)
    return [{"key": ".".join(str(rng.randrange(1, 255)) for _ in range(4))} for _ in range(count)] + [
        {"key": f"2001:db8:{rng.randrange(65536):x}::{rng.randrange(65536):x}"} for _ in range(count // 4)]


def busy(count, seed):
    """Requests that stay open for a while and end in a random order."""
    rng = random.Random(seed)
    steps, held = [], []
    for _ in range(count):
        if held and rng.random() < 0.4:
            steps.append({"release": held.pop(rng.randrange(len(held)))})
        else:
            held.append(len(steps))
            steps.append({"hold": True})
    return steps


A, B, C, D, E = (FIRST + i for i in range(5))
X, Y = sorted(DEAD)
HOUR = {"fail_timeout": "1h"}
SCENARIOS = {
    "round robin": ("", [server(A), server(B), server(C)], requests(12)),
    "weights": ("", [server(A, weight=5), server(B), server(C, weight=2)], requests(24)),
    "down and backup": ("", [server(A), server(B, down=True), server(C, weight=3), server(D, backup=True)], requests(12)),
    "one server fails": ("", [server(A, weight=2), server(X, weight=4, max_fails=3, **HOUR), server(C)], requests(40)),
    "only backup left": ("", [server(X, **HOUR), server(Y, **HOUR), server(C, backup=True), server(D, backup=True, weight=2)], requests(10)),
    "round robin while busy": ("", [server(A, max_conns=2), server(B, weight=2), server(C, max_conns=1)], busy(40, 1)),
    "least connections": ("least_conn", [server(A), server(B), server(C)], busy(80, 2)),
    "least connections with weights": ("least_conn", [server(A, weight=3), server(B), server(C, weight=2)], busy(120, 3)),
    "least connections, one fails": ("least_conn", [server(A), server(X, max_fails=2, **HOUR), server(C, weight=2)], busy(60, 4)),
    "client address": ("ip_hash", [server(A), server(B), server(C)], addresses(80)),
    "client address with weights": ("ip_hash", [server(A, weight=3), server(B, down=True), server(C), server(D, weight=2)], addresses(80)),
    "client address, one fails": ("ip_hash", [server(A), server(X, **HOUR), server(C)], addresses(40)),
    "hash": ("hash $request_uri", [server(A), server(B), server(C)], keys(80)),
    "hash with weights": ("hash $request_uri", [server(A, weight=3), server(B, down=True), server(C), server(D, weight=2)], keys(80)),
    "hash, two fail": ("hash $request_uri", [server(A), server(X, **HOUR), server(C), server(Y, max_fails=5, **HOUR)], keys(80)),
    "consistent hash": ("hash $request_uri consistent", [server(A), server(B), server(C)], keys(120)),
    "consistent hash with weights": ("hash $request_uri consistent", [server(A, weight=3), server(B, down=True), server(C), server(D, weight=2), server(E)], keys(120)),
    "consistent hash, one fails": ("hash $request_uri consistent", [server(A), server(X, **HOUR), server(C)], keys(80)),
}


def upstream(index, method, servers):
    lines = [f"    upstream u{index} {{"]
    lines += [f"        {method};"] if method else []
    for item in servers:
        options = "".join(f" {k}" if v is True else f" {k}={v}" for k, v in item.items() if k != "port")
        lines.append(f"        server 127.0.0.1:{item['port']}{options};")
    return "\n".join(lines + ["    }"])


def config(main, port, http=""):
    blocks = [upstream(i, method, servers) for i, (method, servers, _) in enumerate(SCENARIOS.values())]
    names = "\n".join(f"        server {{ listen 127.0.0.1:{port}; server_name s{i}; location / {{ proxy_pass http://u{i}; }} }}" for i in range(len(SCENARIOS)))
    return f"""
{main}
events {{ }}
http {{
    access_log off;
    {http}
    set_real_ip_from 127.0.0.1;
    real_ip_header X-Client;
    add_header X-Addr $upstream_addr always;
{chr(10).join(blocks)}
{names}
}}
"""


class Backends:
    """Servers that answer at once, or when they are told to."""

    def __init__(self):
        self.arrived = {}
        self.released = {}
        for port in range(FIRST, LAST + 1):
            if port not in DEAD:
                listener = socket.create_server(("127.0.0.1", port), backlog=200)
                threading.Thread(target=self.accept, args=(listener,), daemon=True).start()

    def accept(self, listener):
        while True:
            connection, _ = listener.accept()
            threading.Thread(target=self.serve, args=(connection,), daemon=True).start()

    def serve(self, connection):
        with connection:
            data = b""
            while b"\r\n\r\n" not in data:
                part = connection.recv(65536)
                if not part:
                    return
                data += part
            found = re.search(rb"X-Hold: (\S+)", data)
            if found:
                name = found[1].decode()
                self.arrived[name].set()
                self.released[name].wait(60)
            connection.sendall(b"HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok")

    def hold(self, name):
        self.arrived[name] = threading.Event()
        self.released[name] = threading.Event()


def send(port, index, step, hold=None):
    connection = socket.create_connection(("127.0.0.1", port))
    connection.settimeout(60)
    key = step.get("key", "/")
    is_path = key.startswith("/")
    lines = [f"GET {key if is_path else '/'} HTTP/1.1", f"Host: s{index}", "Connection: close"]
    lines += [] if is_path else [f"X-Client: {key}"]
    lines += [f"X-Hold: {hold}"] if hold else []
    connection.sendall(("\r\n".join(lines) + "\r\n\r\n").encode())
    return connection


def result(connection):
    data = b""
    with connection:
        while part := connection.recv(65536):
            data += part
    found = re.search(rb"X-Addr: ([^\r]*)", data)
    # Without a server nginx shows the name of the group instead of an address.
    return [int(p) for p in re.findall(rb":(\d+)", found[1])] if found else []


def run(port, backends, prefix):
    answers = {}
    for index, (name, (_, _, steps)) in enumerate(SCENARIOS.items()):
        chosen, held = [None] * len(steps), {}
        for number, step in enumerate(steps):
            if "release" in step:
                target = step["release"]
                if target in held:
                    backends.released[f"{prefix}-{index}-{target}"].set()
                    chosen[target] = result(held.pop(target))
                    # The server counts the request as finished only after the client has the answer.
                    time.sleep(0.01)
            elif step.get("hold"):
                key = f"{prefix}-{index}-{number}"
                backends.hold(key)
                held[number] = send(port, index, step, key)
                if not backends.arrived[key].wait(5):
                    chosen[number] = result(held.pop(number))
            else:
                chosen[number] = result(send(port, index, step))
        for number, connection in held.items():
            backends.released[f"{prefix}-{index}-{number}"].set()
            chosen[number] = result(connection)
        answers[name] = chosen
    return answers


def start(command, port):
    process = subprocess.Popen(command)
    for _ in range(100):
        try:
            socket.create_connection(("127.0.0.1", port)).close()
            return process
        except OSError:
            time.sleep(0.05)
    process.kill()
    sys.exit(f"{command[0]} does not start")


def main():
    options = argparse.ArgumentParser(description=__doc__)
    options.add_argument("--nginx", required=True)
    options.add_argument("--server", help="netwebserver, to compare it")
    options.add_argument("--record", help="save what nginx does, for the unit tests")
    options = options.parse_args()
    backends = Backends()
    with tempfile.TemporaryDirectory() as folder:
        os.makedirs(f"{folder}/n/logs")
        with open(f"{folder}/n.conf", "w", encoding="utf-8") as file:
            file.write(config(f"daemon off; master_process off; worker_processes 1; pid {folder}/n.pid; error_log {folder}/n.log;", NGINX,
                "".join(f"{kind}_temp_path {folder}/n/{kind};" for kind in ("client_body", "proxy", "fastcgi", "uwsgi", "scgi"))))
        process = start([options.nginx, "-p", f"{folder}/n", "-c", f"{folder}/n.conf"], NGINX)
        try:
            expected = run(NGINX, backends, "n")
        finally:
            process.terminate()
            process.wait()
        if options.record:
            scenarios = [{"name": name, "method": method, "servers": servers, "steps": [
                step if chosen is None else {**step, "servers": chosen} for step, chosen in zip(steps, expected[name])]}
                for name, (method, servers, steps) in SCENARIOS.items()]
            with open(options.record, "w", encoding="utf-8", newline="\n") as file:
                file.write("[\n" + ",\n".join(json.dumps(s, separators=(",", ":")) for s in scenarios) + "\n]\n")
            print(f"recorded {len(scenarios)} scenarios")
        if not options.server:
            return 0
        os.makedirs(f"{folder}/o/conf")
        with open(f"{folder}/o/conf/netwebserver.conf", "w", encoding="utf-8") as file:
            file.write(config("error_log logs/error.log;", OURS))
        process = start([options.server, "-p", f"{folder}/o"], OURS)
        try:
            actual = run(OURS, backends, "o")
        finally:
            process.terminate()
            process.wait()
    different = 0
    for name in SCENARIOS:
        wrong = [i for i, (a, b) in enumerate(zip(expected[name], actual[name])) if a != b]
        different += bool(wrong)
        count = sum(a is not None for a in expected[name])
        print(f"{'DIFFERENT' if wrong else 'same':10} {name}: {count} requests" + (f", first at {wrong[0]}: nginx {expected[name][wrong[0]]}, ours {actual[name][wrong[0]]}" if wrong else ""))
    print(f"{len(SCENARIOS)} scenarios, {different} different")
    return 1 if different else 0


if __name__ == "__main__":
    sys.exit(main())
