#!/usr/bin/env python3
"""The server behind the proxy for the browser checks: uploads, events and WebSocket. backend.py ADDRESS PORT DIR [make]

With "make" it first writes the files of the site to DIR."""
import asyncio, base64, hashlib, os, random, sys


def make(root):
    os.makedirs(root + "/small", exist_ok=True)
    os.makedirs(root + "/image", exist_ok=True)
    def write(name, data):
        with open(f"{root}/{name}", "wb") as f:
            f.write(data)
    for i in range(300):
        write(f"small/{i}.txt", f"{i}\n".encode() * (i + 1))
    for i in range(100):
        write(f"image/{i}.svg", f'<svg xmlns="http://www.w3.org/2000/svg" width="{10 + i}" height="10"><rect width="9" height="9"/></svg>'.encode())
    make_random = random.Random(1)
    big = make_random.randbytes(50_000_000)
    words = " ".join(make_random.choice(["one", "two", "three", "füür", "五"]) for _ in range(200_000)).encode()
    write("big.bin", big)
    write("big.sha", hashlib.sha256(big).hexdigest().encode())
    write("words.txt", words)
    write("words.sha", hashlib.sha256(words).hexdigest().encode())
    write("1k.bin", big[:1024])


async def body(reader, headers):
    if headers.get("transfer-encoding", "") == "chunked":
        while size := int(await reader.readline(), 16):
            yield await reader.readexactly(size)
            await reader.readline()
        await reader.readline()
    else:
        left = int(headers.get("content-length", 0))
        while left:
            data = await reader.read(min(left, 65536))
            if not data:
                raise ConnectionError("body cut off")
            left -= len(data)
            yield data


async def socket(reader, writer, headers):
    accept = base64.b64encode(hashlib.sha1((headers["sec-websocket-key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest()).decode()
    writer.write(f"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n".encode())
    message, kind = b"", 1
    while True:
        first, second = await reader.readexactly(2)
        size = second & 127
        if size > 125:
            size = int.from_bytes(await reader.readexactly(2 if size == 126 else 8), "big")
        mask = await reader.readexactly(4)
        data = await reader.readexactly(size)
        data = (int.from_bytes(data, "big") ^ int.from_bytes((mask * (size // 4 + 1))[:size], "big")).to_bytes(size, "big")
        code = first & 15
        if code == 8:
            writer.write(bytes([0x88, len(data)]) + data)
            return await writer.drain()
        kind = code or kind
        message += data
        if first & 128:
            size = len(message)
            head = bytes([0x80 | kind]) + (bytes([size]) if size < 126 else b"\x7e" + size.to_bytes(2, "big") if size < 65536 else b"\x7f" + size.to_bytes(8, "big"))
            writer.write(head + message)
            await writer.drain()
            message = b""


async def client(reader, writer):
    try:
        while line := await reader.readline():
            path = line.split()[1].decode()
            headers = {}
            while (line := await reader.readline()).strip():
                name, value = line.decode("latin-1").split(":", 1)
                headers[name.lower()] = value.strip()
            if path == "/socket":
                return await socket(reader, writer, headers)
            digest = hashlib.sha256()
            async for data in body(reader, headers):
                digest.update(data)
            if path == "/events":
                writer.write(b"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-store\r\nX-Accel-Buffering: no\r\nConnection: close\r\n\r\n")
                for i in range(20):
                    writer.write(f"data: {i}\n\n".encode())
                    await writer.drain()
                    await asyncio.sleep(0.2)
                return
            answer = digest.hexdigest().encode()
            writer.write(b"HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: %d\r\n\r\n%s" % (len(answer), answer))
            await writer.drain()
    except (ConnectionError, asyncio.IncompleteReadError):
        pass
    finally:
        writer.close()


async def main():
    address, port, root = sys.argv[1:4]
    if sys.argv[4:] == ["make"]:
        make(root)
    async with await asyncio.start_server(client, address, int(port)) as server:
        print("ready", flush=True)
        await server.serve_forever()

asyncio.run(main())
