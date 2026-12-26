#!/usr/bin/env python3
"""A long test with mixed traffic. See README.md in this folder.

  soak.py site DIR                      write the files of the site
  soak.py backend ADDRESS PORT          the server behind the proxy
  soak.py load ADDRESS --name N ...     the clients: checks every answer, writes load.csv and errors.log
  soak.py watch --program P ...         on the server's machine: memory, handles, reloads, writes watch.csv
  soak.py report WATCH.csv [LOAD.csv]   what changed over time

Only the standard library is needed, and psutil for "watch" on Windows."""
import argparse, asyncio, base64, collections, csv, gc, hashlib, os, random, re, shutil, socket, ssl, statistics, struct, subprocess, sys, tempfile, time

FILES = 200


def content(seed, size):
    """Both ends can make the same bytes, so every answer can be checked."""
    block = hashlib.sha512(str(seed).encode()).digest()
    return (block * (size // 64 + 1))[:size]


def file_size(i):
    return [0, 1, 700, 1024, 4000, 4097, 9000, 16384, 33000, 70000, 131072, 300000][i % 12] + i // 12


def text(i):
    return (f"line {i} of a text that compresses well\n" * (50 + i * 20)).encode()


def make_site(root):
    for name, count, make in (("f", FILES, lambda i: content(i, file_size(i))), ("t", 20, text)):
        os.makedirs(f"{root}/{name}", exist_ok=True)
        for i in range(count):
            with open(f"{root}/{name}/{i}.{'bin' if name == 'f' else 'txt'}", "wb") as f:
                f.write(make(i))
    with open(f"{root}/large.bin", "wb") as f:
        f.write(content("large", 10_000_000))
    with open(f"{root}/index.html", "wb") as f:
        f.write(b"soak")


async def tidy():
    """Broken connections leave cycles that hold whole answers. Python counts objects, not bytes, so on its own it frees them far too late."""
    while True:
        await asyncio.sleep(10)
        gc.collect()


# --- HTTP/1.1, just enough for both ends ---

async def read_head(reader):
    head = await reader.readuntil(b"\r\n\r\n")
    first, *lines = head[:-4].decode("latin-1").split("\r\n")
    return first, {k.strip().lower(): v.strip() for k, v in (line.split(":", 1) for line in lines)}


async def read_body(reader, headers, method="GET", status=200):
    if method == "HEAD" or status in (204, 304):
        return b""
    if headers.get("transfer-encoding") == "chunked":
        data = bytearray()
        while size := int(await reader.readline(), 16):
            data += await reader.readexactly(size)
            await reader.readexactly(2)
        await reader.readline()
        return bytes(data)
    return await reader.readexactly(int(headers["content-length"]))


# --- Backend ---

async def serve(reader, writer):
    try:
        while True:
            first, headers = await read_head(reader)
            method, path, _ = first.split(" ")
            if headers.get("upgrade", "").lower() == "websocket":
                accept = base64.b64encode(hashlib.sha1((headers["sec-websocket-key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest()).decode()
                writer.write(f"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n".encode())
                await writer.drain()
                # Whatever comes in goes back, frame by frame, without the mask.
                while True:
                    code, size, data = await read_frame(reader)
                    writer.write(frame(code & 15, data, mask=False))
                    await writer.drain()
                    if code & 15 == 8:
                        return
            if method == "POST":
                digest = hashlib.sha256()
                if headers.get("transfer-encoding") == "chunked":
                    digest.update(await read_body(reader, headers))
                else:
                    left = int(headers.get("content-length", 0))
                    while left:
                        data = await reader.read(min(left, 65536))
                        if not data:
                            return
                        left -= len(data)
                        digest.update(data)
                answer, chunked, extra = digest.hexdigest().encode(), False, ""
            else:
                # /KIND/SEED/SIZE
                _, kind, seed, size = path.split("?")[0].split("/")
                answer, chunked = content(seed, int(size)), kind == "chunked"
                extra = "Cache-Control: max-age=20\r\nETag: \"1\"\r\n" if kind == "cached" else ""
                if kind == "slow":
                    await asyncio.sleep(1.5)
            if chunked:
                writer.write(f"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n{extra}\r\n".encode())
                for i in range(0, len(answer), 5000):
                    part = answer[i:i + 5000]
                    writer.write(b"%x\r\n%s\r\n" % (len(part), part))
                    await writer.drain()
                writer.write(b"0\r\n\r\n")
            else:
                writer.write(f"HTTP/1.1 200 OK\r\nContent-Length: {len(answer)}\r\n{extra}\r\n".encode() + answer)
            await writer.drain()
    except (OSError, asyncio.IncompleteReadError, asyncio.LimitOverrunError, ValueError):
        pass
    finally:
        writer.close()


async def backend(address, port):
    # Two servers, so that the balancer has a choice.
    servers = [await asyncio.start_server(serve, address, port + i) for i in range(2)]
    await asyncio.gather(tidy(), *(s.serve_forever() for s in servers))


# --- WebSocket ---

def frame(code, data, mask=True, first=0x80, size=None):
    size = len(data) if size is None else size
    bit = 128 if mask else 0
    head = bytes([first | code]) + (bytes([bit | size]) if size < 126 else bytes([bit | 126]) + struct.pack(">H", size) if size < 65536 else bytes([bit | 127]) + struct.pack(">Q", size))
    if not mask:
        return head + data
    key = os.urandom(4)
    return head + key + xor(data, key)


def xor(data, key):
    n = len(data)
    return (int.from_bytes(data, "big") ^ int.from_bytes((key * (n // 4 + 1))[:n], "big")).to_bytes(n, "big")


async def read_frame(reader):
    code, second = await reader.readexactly(2)
    size = second & 127
    if size > 125:
        size = int.from_bytes(await reader.readexactly(2 if size == 126 else 8), "big")
    if size > 10_000_000:
        raise ValueError("too long")
    key = await reader.readexactly(4) if second & 128 else None
    data = await reader.readexactly(size)
    return code, size, xor(data, key) if key else data


# --- Load ---

class Wrong(Exception):
    pass


class Load:
    def __init__(self, o):
        self.o, self.counts, self.times, self.errors = o, collections.Counter(), [], 0
        self.tls = ssl.create_default_context(cafile=o.ca)
        self.tls.verify_flags &= ~ssl.VERIFY_X509_STRICT  # Certificates that openssl makes for a test lack some extensions.
        self.random = random.Random()
        os.makedirs(o.out, exist_ok=True)
        self.log = open(f"{o.out}/errors.log", "a", buffering=1)

    def fail(self, kind, error):
        self.counts["error"] += 1
        self.errors += 1
        if self.errors < 20000:
            self.log.write(f"{time.strftime('%Y-%m-%dT%H:%M:%S')} {kind}: {type(error).__name__} {error}\n")

    async def connect(self, tls):
        o = self.o
        return await asyncio.wait_for(asyncio.open_connection(o.address, o.https if tls else o.http, limit=1 << 18, **({"ssl": self.tls, "server_hostname": o.name} if tls else {})), 20)

    async def exchange(self, conn, method, path, headers="", body=b""):
        reader, writer = conn
        writer.write(f"{method} {path} HTTP/1.1\r\nHost: {self.o.name}\r\n{headers}\r\n".encode() + body)
        await writer.drain()
        first, got = await read_head(reader)
        status = int(first.split(" ")[1])
        return status, got, await read_body(reader, got, method, status)

    def pick(self):
        """Returns kind, method, path, headers, body and the check for the answer."""
        r = self.random
        i = r.randrange(FILES)
        data = lambda want, status=200: lambda s, h, b: s == status and b == want
        kinds = {"file": 40, "file from cache": 10, "range": 5, "unchanged": 5, "head": 2, "missing": 3, "text": 8, "proxy": 14, "chunked": 5, "cached": 10, "upload": 4, "slow": 1, "large": 1, "list": 1}
        if self.o.php:
            kinds["php"] = 4
        kind = r.choices(list(kinds), kinds.values())[0]
        if kind in ("file", "file from cache"):
            return kind, "GET", f"/{'kept' if kind != 'file' else 'f'}/{i}.bin", "", b"", data(content(i, file_size(i)))
        if kind == "range":
            a = r.randrange(9_000_000)
            b = a + r.randrange(200_000)
            return kind, "GET", "/large.bin", f"Range: bytes={a}-{b}\r\n", b"", lambda s, h, d: s == 206 and d == (content("large", 64) * ((b - a) // 64 + 3))[a % 64:a % 64 + b - a + 1]
        if kind == "unchanged":
            return kind, "GET", f"/f/{i}.bin", "If-None-Match: *\r\n", b"", lambda s, h, d: s == 304
        if kind == "head":
            return kind, "HEAD", f"/f/{i}.bin", "", b"", lambda s, h, d: s == 200 and int(h["content-length"]) == file_size(i)
        if kind == "missing":
            return kind, "GET", f"/f/none{r.randrange(10**6)}", "", b"", lambda s, h, d: s == 404
        if kind == "text":
            n = r.randrange(20)
            def packed(s, h, d):
                import zlib
                return s == 200 and h.get("content-encoding") == "gzip" and zlib.decompress(d, 31) == text(n)
            return kind, "GET", f"/t/{n}.txt", "Accept-Encoding: gzip\r\n", b"", packed
        if kind == "upload":
            body = os.urandom(r.choice([1, 5000, 100_000, 2_000_000]))
            want = hashlib.sha256(body).hexdigest().encode()
            if r.random() < .5:
                return kind, "POST", "/upload", f"Content-Length: {len(body)}\r\n", body, data(want)
            return kind, "POST", "/upload", "Transfer-Encoding: chunked\r\n", b"%x\r\n%s\r\n0\r\n\r\n" % (len(body), body), data(want)
        if kind == "large":
            return kind, "GET", "/large.bin", "", b"", data(content("large", 10_000_000))
        if kind == "list":
            return kind, "GET", "/f/", "", b"", lambda s, h, d: s == 200 and d.count(b".bin</a>") == FILES
        if kind == "php":
            return kind, "GET", f"/soak.php?n={i}", "", b"", data(str(i * 7).encode())
        size = r.choice([0, 10, 1000, 8000, 100_000, 1_000_000]) if kind != "cached" else r.choice([500, 40_000, 200_000])
        seed = r.randrange(10**9) if kind != "cached" else r.randrange(3000)
        return kind, "GET", f"/{kind}/{seed}/{size}", "", b"", data(content(seed, size))

    async def normal(self, index, pause):
        """One client that keeps its connection for a while."""
        tls, conn, left, used = index % 2 == 1, None, 0, 0
        while True:
            await asyncio.sleep(self.random.expovariate(1 / pause))
            kind, method, path, headers, body, check = self.pick()
            start = time.perf_counter()
            try:
                for attempt in range(2):
                    if conn is None or left <= 0:
                        if conn:
                            conn[1].close()
                        conn, left, used = await self.connect(tls), self.random.choice([1, 5, 50, 500]), 0
                    try:
                        status, got, answer = await asyncio.wait_for(self.exchange(conn, method, path, headers, body), 60)
                        break
                    except (ConnectionError, asyncio.IncompleteReadError) as e:
                        # A server may close a connection between two requests. Anything else is an error.
                        if attempt or not used or getattr(e, "partial", b""):
                            raise
                        self.counts["reopened"] += 1
                        conn[1].close()
                        conn = None
                if not check(status, got, answer):
                    raise Wrong(f"{method} {path} {status} {len(answer)} bytes {got}")
                used, left = used + 1, left - 1
                self.counts[kind] += 1
                if kind not in ("slow", "large", "upload"):
                    self.times.append(time.perf_counter() - start)
                if got.get("connection") == "close":
                    left = 0
            except Exception as e:
                self.fail(f"{kind} {path} {'https' if tls else 'http'} use {used}", e)
                if conn:
                    conn[1].close()
                conn = None
                await asyncio.sleep(1)

    async def websocket(self):
        while True:
            await asyncio.sleep(self.random.random() * 4)
            writer = None
            try:
                reader, writer = await self.connect(self.random.random() < .5)
                writer.write(f"GET /socket HTTP/1.1\r\nHost: {self.o.name}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n".encode())
                first, _ = await asyncio.wait_for(read_head(reader), 20)
                if " 101 " not in first:
                    raise Wrong(first)
                for _ in range(self.random.randrange(1, 60)):
                    data = os.urandom(self.random.choice([1, 125, 126, 5000, 65535, 70000]))
                    writer.write(frame(2, data))
                    _, _, back = await asyncio.wait_for(read_frame(reader), 20)
                    if back != data:
                        raise Wrong("another message came back")
                    self.counts["message"] += 1
                    await asyncio.sleep(self.random.random() * .5)
                if self.random.random() < .5:
                    writer.write(frame(8, b"\x03\xe8"))
                    await asyncio.wait_for(read_frame(reader), 20)
                self.counts["websocket"] += 1
            except Exception as e:
                self.fail("websocket", e)
            finally:
                if writer:
                    writer.close()

    async def idle(self):
        """Opens many connections and uses each of them once in a while."""
        async def one(n):
            await asyncio.sleep(n * .05)
            conn = None
            while True:
                try:
                    conn = conn or await self.connect(n % 3 != 0)
                    status, _, _ = await asyncio.wait_for(self.exchange(conn, "GET", "/f/1.bin"), 30)
                    if status != 200:
                        raise Wrong(status)
                    self.counts["idle"] += 1
                    await asyncio.sleep(30 + self.random.random() * 25)
                except (ConnectionError, asyncio.IncompleteReadError):
                    self.counts["idle closed"] += 1
                    conn[1].close() if conn else None
                    conn = None
                    await asyncio.sleep(1)
                except Exception as e:
                    self.fail("idle", e)
                    conn = None
                    await asyncio.sleep(1)
        await asyncio.gather(*(one(n) for n in range(self.o.idle)))

    async def rude(self):
        """Clients that break the rules or vanish. Their own errors do not matter."""
        r = self.random
        host = f"Host: {self.o.name}\r\n"
        while True:
            await asyncio.sleep(r.random() * 2)
            writer = None
            try:
                what = r.choice(["half a head", "reset", "noise", "raw tls", "frames", "slow reader", "long head", "cut upload"])
                reader, writer = await self.connect(what != "raw tls" and r.random() < .6)
                raw = writer.get_extra_info("socket")
                if what == "half a head":
                    writer.write(f"GET /f/1.bin HTTP/1.1\r\n{host}X-A: ".encode())
                    await asyncio.sleep(r.random() * 5)
                elif what == "reset":
                    writer.write(f"GET {r.choice(['/large.bin', '/proxy/1/9000000', '/chunked/2/3000000'])} HTTP/1.1\r\n{host}\r\n".encode())
                    await reader.read(r.randrange(1, 300_000))
                elif what == "noise":
                    writer.write(os.urandom(r.randrange(1, 9000)))
                    await asyncio.wait_for(reader.read(1000), 2)
                elif what == "raw tls":
                    with socket.create_connection((self.o.address, self.o.https), 5) as s:
                        s.sendall(b"\x16\x03\x01\x02\x00\x01\x00\x01\xfc\x03\x03" + os.urandom(r.randrange(0, 500)))
                elif what == "frames":
                    writer.write(f"GET /socket HTTP/1.1\r\n{host}Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n".encode())
                    for _ in range(r.randrange(12)):
                        writer.write(r.choice([os.urandom(r.randrange(1, 4000)), frame(r.randrange(16), os.urandom(r.choice([0, 125, 126, 66000])), first=r.choice([0, 128, 240])), frame(2, b"x", size=2**63 - 1)]))
                    await writer.drain()
                elif what == "slow reader":
                    writer.write(f"GET /large.bin HTTP/1.1\r\n{host}\r\n".encode())
                    for _ in range(20):
                        await reader.read(20_000)
                        await asyncio.sleep(.5)
                elif what == "long head":
                    writer.write(f"GET / HTTP/1.1\r\n{host}X-A: ".encode() + b"a" * 100_000 + b"\r\n\r\n")
                    await asyncio.wait_for(reader.read(1000), 2)
                else:
                    writer.write(f"POST /upload HTTP/1.1\r\n{host}Content-Length: 1000000\r\n\r\n".encode() + os.urandom(r.randrange(200_000)))
                    await writer.drain()
                if r.random() < .5:
                    raw.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack("ii", 1, 0))
                self.counts["rude"] += 1
            except ConnectionRefusedError as e:
                self.fail("rude", e)
            except Exception:
                self.counts["rude"] += 1
            finally:
                if writer:
                    writer.transport.abort()

    async def curl(self, version):
        """HTTP/2 and HTTP/3 with a client that is not ours."""
        while True:
            await asyncio.sleep(3 + self.random.random() * 4)
            folder = tempfile.mkdtemp(prefix="soak")
            try:
                want = {}
                arguments = ["curl", "-sS", "-Z", "--parallel-max", "20", "-m", "60", "--cacert", self.o.ca, "--connect-to", f"{self.o.name}:{self.o.https}:{self.o.address}:{self.o.https}", version, "-w", "%{http_code} %{http_version}\\n"]
                for n in range(30):
                    i, seed, size = self.random.randrange(FILES), self.random.randrange(10**6), self.random.choice([100, 20_000, 300_000])
                    path, answer = self.random.choice([(f"/f/{i}.bin", content(i, file_size(i))), (f"/kept/{i}.bin", content(i, file_size(i))), (f"/proxy/{seed}/{size}", content(seed, size)), (f"/cached/{seed % 3000}/500", content(seed % 3000, 500))])
                    want[f"{folder}/{n}"] = (path, answer)
                    arguments += [f"https://{self.o.name}:{self.o.https}{path}", "-o", f"{folder}/{n}"]
                process = await asyncio.create_subprocess_exec(*arguments, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
                out, problem = await process.communicate()
                lines = out.decode().split("\n")[:-1]
                expected = "200 3" if "3" in version else "200 2"
                if process.returncode or len(lines) != 30 or any(line != expected for line in lines):
                    raise Wrong(f"{process.returncode} {collections.Counter(lines)} {problem.decode()[:300]}")
                for name, (path, answer) in want.items():
                    got = open(name, "rb").read() if os.path.exists(name) else b""  # curl makes no file for an empty answer
                    if got != answer:
                        raise Wrong(f"{path}: {len(got)} bytes instead of {len(answer)}, or others")
                self.counts["h3" if "3" in version else "h2"] += 30
            except Exception as e:
                self.fail(version, e)
            finally:
                shutil.rmtree(folder, ignore_errors=True)

    async def burst(self):
        """Full speed for a short time."""
        n = 0
        while True:
            await asyncio.sleep(self.o.burst_every)
            path, mode = [("/f/3.bin", ["--h1"]), ("/f/7.bin", []), ("/proxy/1/1000", ["--h1"]), ("/kept/3.bin", []), ("/cached/1/500", ["--h1"]), ("/none", [])][n % 6]
            n += 1
            process = await asyncio.create_subprocess_exec("h2load", "-c", "100", "-t", "2", "-D", str(self.o.burst), "-m", "1" if mode else "10", *mode, "--connect-to", f"{self.o.address}:{self.o.https}", f"https://{self.o.name}:{self.o.https}{path}", stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
            out = (await process.communicate())[0].decode()
            found = re.search(r"requests: .*? (\d+) done, .*? (\d+) failed, (\d+) errored, (\d+) timeout", out)
            speed = re.search(r"([\d.]+) req/s", out)
            self.log.write(f"{time.strftime('%Y-%m-%dT%H:%M:%S')} # burst {path} {speed[1] if speed else '?'}/s\n")
            if found and not mode:
                # h2load does not repeat requests that a reload has turned away, as HTTP/2 asks it to. curl does.
                self.counts["burst turned away"] += int(found[3])
                failed = int(found[2]) - int(found[3]) if path != "/none" else 0
            else:
                failed = int(found[3]) + (int(found[2]) if path != "/none" else 0) if found else 1
            if failed or int(found[4]):
                self.fail("burst " + path, Wrong(found[0] if found else out[-300:]))
            self.counts["burst"] += int(found[1]) if found else 0

    async def write(self):
        new = not os.path.exists(f"{self.o.out}/load.csv")
        with open(f"{self.o.out}/load.csv", "a", newline="", buffering=1) as f:
            out = csv.writer(f)
            if new:
                out.writerow(["time", "answers", "errors", "median_ms", "p99_ms", "max_ms", "kinds"])
            while True:
                await asyncio.sleep(60)
                times, self.times = sorted(self.times), []
                counts, self.counts = self.counts, collections.Counter()
                errors = counts.pop("error", 0)
                at = lambda q: round(times[min(int(len(times) * q), len(times) - 1)] * 1000, 1) if times else ""
                out.writerow([time.strftime("%Y-%m-%dT%H:%M:%S"), len(times), errors, at(.5), at(.99), at(1), " ".join(f"{k.replace(' ', '_')}={v}" for k, v in sorted(counts.items()))])

    async def run(self):
        o = self.o
        jobs = [self.normal(i, o.clients / o.rate) for i in range(o.clients)] + [self.websocket() for _ in range(5)] + [self.rude() for _ in range(3)] + [self.idle(), self.write(), tidy()]
        jobs += [self.curl(f"--http{v}") for v in o.curl.split(",") if v] + ([self.burst()] if o.burst else [])
        tasks = [asyncio.create_task(job) for job in jobs]
        done, _ = await asyncio.wait(tasks, timeout=o.hours * 3600, return_when=asyncio.FIRST_EXCEPTION)
        for task in done:
            task.result()
        # Leave at once: the clients have nothing to finish.
        os._exit(0)


# --- Watch ---

def find(program):
    """The process that runs the program as a server."""
    if os.name == "nt":
        import psutil
        found = [p for p in psutil.process_iter(["exe", "create_time"]) if (p.info["exe"] or "").lower() == program.lower()]
        return min(found, key=lambda p: p.info["create_time"]).pid if found else None
    found = []
    for pid in filter(str.isdigit, os.listdir("/proc")):
        try:
            if os.readlink(f"/proc/{pid}/exe") == program:
                found.append(int(pid))
        except OSError:
            pass
    return min(found) if found else None


def measure(pid):
    if os.name == "nt":
        import psutil
        p = psutil.Process(pid)
        memory = p.memory_info()
        cpu = p.cpu_times()
        return memory.rss, memory.private, p.num_handles(), p.num_threads(), cpu.user + cpu.system
    status = dict(line.split(":", 1) for line in open(f"/proc/{pid}/status"))
    fields = open(f"/proc/{pid}/stat").read().rsplit(")", 1)[1].split()
    kb = lambda name: int(status[name].split()[0]) * 1024
    return kb("VmRSS"), kb("RssAnon") + kb("VmSwap"), len(os.listdir(f"/proc/{pid}/fd")), int(status["Threads"]), (int(fields[11]) + int(fields[12])) / os.sysconf("SC_CLK_TCK")


def watch(o):
    os.makedirs(o.out, exist_ok=True)
    note = open(f"{o.out}/watch.log", "a", buffering=1)
    say = lambda what: note.write(f"{time.strftime('%Y-%m-%dT%H:%M:%S')} {what}\n")
    texts = [open(name, encoding="utf-8").read() for name in (o.config, o.other) if name]
    path = f"{o.out}/watch.csv"
    new = not os.path.exists(path)
    out = csv.writer(open(path, "a", newline="", buffering=1))
    if new:
        out.writerow(["time", "pid", "resident_mb", "private_mb", "handles", "threads", "cpu_s", "log_errors", "disk_free_mb"])
    before, end, minute, seen, errors = find(o.program), time.time() + o.hours * 3600, 0, os.path.getsize(o.errors), 0
    say(f"start, pid {before}")
    while time.time() < end:
        pid = find(o.program)
        if pid != before:
            say(f"RESTARTED: pid {before} is now {pid}")
            before = pid
        try:
            size = os.path.getsize(o.errors)
            with open(o.errors, "rb") as f:
                f.seek(seen if size >= seen else 0)
                part = f.read()
            seen = (seen if size >= seen else 0) + len(part)
            bad = [line for line in part.decode("utf-8", "replace").split("\n") if re.search(r"\[(error|crit|alert|emerg)\]", line)]
            errors += len(bad)
            for line in bad[:5]:
                say(line[:300])
        except OSError as e:
            say(f"the error log: {e}")
        if pid:
            resident, private, handles, threads, cpu = measure(pid)
            out.writerow([time.strftime("%Y-%m-%dT%H:%M:%S"), pid, round(resident / 2**20, 1), round(private / 2**20, 1), handles, threads, round(cpu, 1), errors, shutil.disk_usage(o.out).free // 2**20])
        minute += 1
        command = "reload" if o.reload and minute % o.reload == 0 else "reopen" if o.reload and minute % 60 == 5 else None
        if command:
            if command == "reload" and len(texts) == 2:
                with open(o.config, "w", encoding="utf-8", newline="") as f:
                    f.write(texts[minute // o.reload % 2])
            done = subprocess.run([o.program, "-p", o.prefix, "-c", o.config, "-s", command], capture_output=True, text=True, timeout=120)
            if done.returncode:
                say(f"{command} FAILED {done.returncode} {done.stdout} {done.stderr}")
        time.sleep(60)
    say("end")


# --- Report ---

def report(names):
    rows = list(csv.DictReader(open(names[0])))
    hours = collections.defaultdict(list)
    start = time.mktime(time.strptime(rows[0]["time"], "%Y-%m-%dT%H:%M:%S"))
    for row in rows:
        row["hour"] = (time.mktime(time.strptime(row["time"], "%Y-%m-%dT%H:%M:%S")) - start) / 3600
        hours[int(row["hour"])].append(row)
    print(f"{rows[0]['time']} to {rows[-1]['time']}, {rows[-1]['hour']:.1f} hours, process ids: {', '.join(dict.fromkeys(r['pid'] for r in rows))}, errors in the log: {rows[-1]['log_errors']}")
    fields = ("resident_mb", "private_mb", "handles", "threads")
    middle = lambda part, field: statistics.median(float(r[field]) for r in part)
    print("hour " + " ".join(f"{f:>12}" for f in fields))
    for hour in sorted(hours):
        if hour < 6 or hour % 6 == 0 or hour == max(hours):
            print(f"{hour:4} " + " ".join(f"{middle(hours[hour], f):12.1f}" for f in fields))
    late = [r for r in rows if r["hour"] >= min(6, rows[-1]["hour"] / 3)]
    for field in fields:
        slope = statistics.linear_regression([r["hour"] for r in late], [float(r[field]) for r in late]).slope * 24 if len(late) > 2 else 0
        print(f"{field} after the start phase: {slope:+.2f} a day")
    if len(names) > 1:
        rows = list(csv.DictReader(open(names[1])))
        total = collections.Counter()
        for row in rows:
            for pair in row["kinds"].split():
                kind, count = pair.rsplit("=", 1)
                total[kind] += int(count)
        print(f"errors: {sum(int(r['errors']) for r in rows)}, answers: {sum(v for k, v in total.items() if k not in ('reopened', 'idle_closed', 'rude', 'burst_turned_away'))}")
        print(", ".join(f"{k} {v}" for k, v in total.most_common()))
        print("median of p99 in ms, first and last six hours: " + ", ".join(str(statistics.median(float(r["p99_ms"] or 0) for r in part)) for part in (rows[:360], rows[-360:])))


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    s = p.add_subparsers(dest="command", required=True)
    s.add_parser("site").add_argument("dir")
    b = s.add_parser("backend"); b.add_argument("address"); b.add_argument("port", type=int)
    l = s.add_parser("load"); l.add_argument("address"); l.add_argument("--name", required=True); l.add_argument("--ca", required=True); l.add_argument("--out", required=True)
    l.add_argument("--http", type=int, default=80); l.add_argument("--https", type=int, default=443); l.add_argument("--hours", type=float, default=72); l.add_argument("--rate", type=float, default=100, help="requests per second")
    l.add_argument("--clients", type=int, default=20); l.add_argument("--idle", type=int, default=300); l.add_argument("--curl", default="2", help="2, 3 or 2,3"); l.add_argument("--php", action="store_true")
    l.add_argument("--burst", type=int, default=60, help="seconds of full speed, 0 for none"); l.add_argument("--burst-every", type=int, default=3600)
    w = s.add_parser("watch"); w.add_argument("--program", required=True); w.add_argument("--prefix", required=True); w.add_argument("--config", required=True); w.add_argument("--other", help="a second configuration; reloads change between both")
    w.add_argument("--errors", required=True, help="the error log"); w.add_argument("--out", required=True); w.add_argument("--hours", type=float, default=72); w.add_argument("--reload", type=int, default=10, help="minutes between reloads, 0 for none")
    s.add_parser("report").add_argument("files", nargs="+")
    o = p.parse_args()
    if o.command == "site": make_site(o.dir)
    elif o.command == "backend": asyncio.run(backend(o.address, o.port))
    elif o.command == "load": asyncio.run(Load(o).run())
    elif o.command == "watch": watch(o)
    else: report(o.files)


if __name__ == "__main__":
    main()
