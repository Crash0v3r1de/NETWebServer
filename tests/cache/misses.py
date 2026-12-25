#!/usr/bin/env python3
"""Many clients ask for the same response at the same moment. See README.md."""
import argparse
import asyncio
import os
import subprocess
import sys
import tempfile

CONFIG = """
worker_connections 20000;
http {
    access_log off;
    connections_per_client 0;
    proxy_cache_path cache keys_zone=main:4m max_size=200m;
    server { listen 127.0.0.1:%d backlog=4096; location / { proxy_pass http://127.0.0.1:%d; proxy_cache main; } }
}
"""


async def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True)
    parser.add_argument("--clients", type=int, default=1000)
    parser.add_argument("--rounds", type=int, default=5)
    options = parser.parse_args()
    seen = {}

    async def serve(reader, writer):
        try:
            while True:
                path = (await reader.readuntil(b"\r\n\r\n")).split(b" ")[1].decode()
                seen[path] = seen.get(path, 0) + 1
                await asyncio.sleep(0.5)
                body = b"x" * int(path.split("/")[-1])
                writer.write(b"HTTP/1.1 200 OK\r\nCache-Control: max-age=1000\r\nContent-Length: %d\r\n\r\n" % len(body) + body)
                await writer.drain()
        except (asyncio.IncompleteReadError, ConnectionError):
            writer.close()

    backend = await asyncio.start_server(serve, "127.0.0.1", 0)
    probe = await asyncio.start_server(serve, "127.0.0.1", 0)
    port = probe.sockets[0].getsockname()[1]
    probe.close()
    good = True
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as folder:
        for name in ("conf", "logs"):
            os.mkdir(os.path.join(folder, name))
        with open(os.path.join(folder, "conf", "netwebserver.conf"), "w", encoding="utf-8") as f:
            f.write(CONFIG % (port, backend.sockets[0].getsockname()[1]))
        process = subprocess.Popen([os.path.abspath(options.server), "-p", folder])
        await asyncio.sleep(2)
        try:
            for number in range(options.rounds):
                size = (100, 50_000, 300_000)[number % 3]
                path = f"/{number}/{size}"
                connections = [await asyncio.open_connection("127.0.0.1", port, limit=1 << 20) for _ in range(options.clients)]

                async def ask(reader, writer):
                    writer.write(f"GET {path} HTTP/1.1\r\nHost: a\r\nConnection: close\r\n\r\n".encode())
                    data = await asyncio.wait_for(reader.read(), 60)
                    writer.close()
                    return data.startswith(b"HTTP/1.1 200 ") and data.partition(b"\r\n\r\n")[2] == b"x" * size

                results = await asyncio.gather(*(ask(*c) for c in connections))
                print(f"{options.clients} clients, {size} bytes: {sum(results)} good answers, {seen.get(path, 0)} requests to the server behind")
                good &= all(results) and seen.get(path) == 1
        finally:
            process.kill()
            process.wait()
    sys.exit(not good)


asyncio.run(main())
