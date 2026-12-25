#!/usr/bin/env python3
"""Compares one server process with several. See README.md."""
import argparse
import asyncio
import json
import os
import random
import re
import shutil
import signal
import socket
import statistics
import subprocess
import sys
import tempfile
import time

WINDOWS = os.name == "nt"
PORT, CONTROL, BACKEND, COUNTER = 18080, 18079, 18081, 18082
BUDGET_MB, CONNECTIONS = 1024, 40000
HERE = os.path.dirname(os.path.abspath(__file__))

CONFIG = """
memory_budget {budget}m;
worker_connections {connections};
worker_shutdown_timeout 5s;
error_log logs/error.log warn;
audit_log off;
http {{
    access_log off;
    connections_per_client 0;
    keepalive_requests 100000000;
    limit_req_zone $binary_remote_addr zone=limited:1m rate=100r/s;
    proxy_cache_path cache levels=1:2 keys_zone=main:8m max_size=1g inactive=1h;
    upstream fast {{ server {client}:{backend}; keepalive 256; }}
    upstream counted {{ server {client}:{counter}; keepalive 256; }}
    upstream narrow {{ server {client}:{counter} max_conns=8; queue 5000 timeout=30s; keepalive 8; }}
    server {{
        listen {listen}:{port} backlog=4096;
        root www;
        location /kept/ {{ open_file_cache max=1000; }}
        location /limited/ {{ limit_req zone=limited; }}
        location /cached/ {{ proxy_pass http://fast/; proxy_cache main; proxy_cache_valid 200 1h; }}
        location /counted/ {{ proxy_pass http://counted; proxy_cache main; proxy_cache_valid 200 1h; }}
        location /narrow/ {{ proxy_pass http://narrow; }}
        location /proxy/ {{ proxy_pass http://fast/; }}
    }}
}}
"""


# --- The server machine ---

def tree_folder(folder):
    return sum(os.path.getsize(os.path.join(p, f)) for p, _, files in os.walk(folder) for f in files)


class Worker:
    def __init__(self, model, index, processors):
        self.folder = os.path.join(model.folder, f"w{index}")
        for name in ("conf", "logs", "www/files", "www/kept", "www/limited"):
            os.makedirs(os.path.join(self.folder, name))
        for name in ("files/1k", "kept/1k", "limited/1k"):
            with open(os.path.join(self.folder, "www", name), "wb") as f:
                f.write(b"x" * 1024)
        with open(os.path.join(self.folder, "conf", "netwebserver.conf"), "w", encoding="utf-8") as f:
            f.write(CONFIG.format(budget=BUDGET_MB // model.count, connections=CONNECTIONS // model.count, listen=model.listen,
                                  client=model.client, port=PORT, backend=BACKEND, counter=COUNTER))
        self.model, self.processors, self.process = model, processors, None
        self.start()

    def start(self):
        environment = dict(os.environ)
        prefix = os.path.join(self.folder, "socket")
        if self.model.count > 1:
            environment["NWS_BENCH_SHARED"] = prefix if WINDOWS else "port"
            if WINDOWS and os.path.exists(f"{prefix}.{PORT}"):
                os.remove(f"{prefix}.{PORT}")
        # .NET counts the processors it may use when it starts, so they are set before.
        before = processors_of_this(self.processors)
        try:
            self.process = subprocess.Popen([self.model.program, "-p", self.folder], env=environment, stdin=subprocess.DEVNULL)
        finally:
            processors_of_this(before)
        if self.model.count > 1 and WINDOWS:
            with open(prefix, "wb") as f:
                f.write(self.model.socket.share(self.process.pid))
            os.rename(prefix, f"{prefix}.{PORT}")

    def signal(self, name):
        return subprocess.run([self.model.program, "-p", self.folder, "-s", name], stdin=subprocess.DEVNULL, timeout=60).returncode


def processors_of_this(processors):
    if WINDOWS:
        import psutil
        me = psutil.Process()
        before = me.cpu_affinity()
        me.cpu_affinity(processors)
    else:
        before = sorted(os.sched_getaffinity(0))
        os.sched_setaffinity(0, processors)
    return before


class Model:
    """One process, or a supervisor with several."""

    def __init__(self, program, listen, client, count):
        self.program, self.listen, self.client, self.count = program, listen, client, count
        self.folder = tempfile.mkdtemp(prefix="nws-processes-")
        self.socket = None
        if WINDOWS and count > 1:
            self.socket = socket.socket()
            self.socket.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            self.socket.bind((listen, PORT))
            # A negative number is the only way to a queue of more than 200, and Python does not pass it on.
            import ctypes
            if ctypes.WinDLL("ws2_32").listen(ctypes.c_size_t(self.socket.fileno()), -4096) != 0:
                raise OSError("listen failed")
        everything = current_processors()
        share = len(everything) // count
        self.workers = [Worker(self, i, everything[i * share:(i + 1) * share]) for i in range(count)]
        self.ended = []
        self.watcher = asyncio.create_task(self.watch())

    async def watch(self):
        """Starts a worker again as soon as it has ended, as nginx does."""
        while True:
            for worker in self.workers:
                if worker.process.poll() is not None:
                    self.ended.append(worker.process.returncode)
                    worker.start()
            await asyncio.sleep(0.01)

    def stats(self):
        total = {"private": 0, "cpu": 0.0, "threads": 0, "processes": len(self.workers), "disk": 0}
        for worker in self.workers:
            pid = worker.process.pid
            if WINDOWS:
                import psutil
                p = psutil.Process(pid)
                times = p.cpu_times()
                total["private"] += p.memory_info().private
                total["cpu"] += times.user + times.system
                total["threads"] += p.num_threads()
            else:
                with open(f"/proc/{pid}/smaps_rollup") as f:
                    total["private"] += sum(int(n) * 1024 for n in re.findall(r"^Private_\w+:\s+(\d+)", f.read(), re.M))
                with open(f"/proc/{pid}/stat") as f:
                    fields = f.read().rpartition(")")[2].split()
                total["cpu"] += (int(fields[11]) + int(fields[12])) / os.sysconf("SC_CLK_TCK")
                total["threads"] += int(fields[17])
            total["disk"] += tree_folder(os.path.join(worker.folder, "cache"))
        return total

    def reload(self):
        started = time.perf_counter()
        codes = [w.signal("reload") for w in self.workers]
        return {"seconds": time.perf_counter() - started, "ok": not any(codes)}

    def crash(self):
        self.workers[0].process.kill()
        return {}

    def stop(self):
        self.watcher.cancel()
        for worker in self.workers:
            worker.process.kill()
            worker.process.wait()
        if self.socket:
            self.socket.close()
        errors = ""
        for worker in self.workers:
            path = os.path.join(worker.folder, "logs", "error.log")
            if os.path.exists(path):
                with open(path, encoding="utf-8", errors="replace") as f:
                    errors += f.read()
        shutil.rmtree(self.folder, ignore_errors=True)
        return {"ended": self.ended, "errors": len(errors.splitlines()), "sample": errors[:500]}


def current_processors():
    if WINDOWS:
        import psutil
        return psutil.Process().cpu_affinity()
    return sorted(os.sched_getaffinity(0))


async def serve(options):
    model = None

    async def control(reader, writer):
        nonlocal model
        if writer.get_extra_info("peername")[0] != options.client:
            writer.close()
            return
        try:
            while line := await reader.readline():
                command, *rest = json.loads(line)
                if command == "start":
                    if model:
                        model.stop()
                    model = Model(os.path.abspath(options.program), options.listen, options.client, rest[0])
                    answer = {}
                elif command == "info":
                    answer = {"processors": len(current_processors()), "system": sys.platform}
                elif command == "stop":
                    answer = model.stop() if model else {}
                    model = None
                else:
                    # Beside the watcher, which must see a crash at once.
                    answer = await asyncio.to_thread({"stats": model.stats, "reload": model.reload, "crash": model.crash}[command])
                writer.write(json.dumps(answer).encode() + b"\n")
                await writer.drain()
        finally:
            if model:
                model.stop()
                model = None
            writer.close()

    async with await asyncio.start_server(control, options.listen, CONTROL):
        print("ready", flush=True)
        await asyncio.Event().wait()


# --- The load machine ---

class Remote:
    def __init__(self, reader, writer):
        self.reader, self.writer = reader, writer

    async def ask(self, *command):
        self.writer.write(json.dumps(command).encode() + b"\n")
        line = await self.reader.readline()
        if not line:
            sys.exit("the server role has ended")
        return json.loads(line)


class Counter:
    """A slow server behind the proxy that counts what it gets."""

    def __init__(self):
        self.seen, self.now, self.peak, self.delay = {}, 0, 0, 0.3

    async def serve(self, reader, writer):
        try:
            while True:
                path = (await reader.readuntil(b"\r\n\r\n")).split(b" ")[1].decode()
                self.seen[path] = self.seen.get(path, 0) + 1
                self.now += 1
                self.peak = max(self.peak, self.now)
                await asyncio.sleep(self.delay)
                self.now -= 1
                writer.write(b"HTTP/1.1 200 OK\r\nContent-Length: 4096\r\n\r\n" + b"x" * 4096)
                await writer.drain()
        except (asyncio.IncompleteReadError, ConnectionError):
            writer.close()


def browser_headers():
    with open(os.path.join(HERE, "..", "requests", "browser.http"), encoding="ascii") as f:
        lines = f.read().splitlines()[1:]
    # Without the condition, so that the answer has a body.
    return [l for l in lines if l and not l.lower().startswith(("if-none-match", "host"))]


async def run(*command):
    process = await asyncio.create_subprocess_exec(*command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    output = (await process.communicate())[0].decode()
    if process.returncode != 0:
        sys.exit(f"{command[0]} failed: {output[-2000:]}")
    return output


def busy():
    with open("/proc/stat") as f:
        values = list(map(int, f.readline().split()[1:9]))
    return sum(values) - values[3] - values[4], sum(values)


class Measure:
    def __init__(self, remote, options):
        self.remote, self.options = remote, options
        self.url = f"http://{options.server}:{PORT}"
        self.headers = [x for h in browser_headers() for x in ("-H", h)]

    async def highest(self, path, extra=()):
        """The highest rate with 256 connections, and the processor time for each request."""
        before, start = await self.remote.ask("stats"), busy()
        output = await run("wrk", "-t4", "-c256", f"-d{self.options.seconds}s", *self.headers, *extra, self.url + path)
        after, end = await self.remote.ask("stats"), busy()
        requests = int(re.search(r"(\d+) requests in", output)[1])
        failed = sum(map(int, re.findall(r"Non-2xx or 3xx responses: (\d+)", output)))
        errors = dict(re.findall(r"(connect|read|write|timeout) (\d+)", output))
        failed += sum(map(int, errors.values()))
        return {"rate": float(re.search(r"Requests/sec:\s+([\d.]+)", output)[1]), "cpu_us": (after["cpu"] - before["cpu"]) / requests * 1e6,
                "failed": failed, "errors": errors, "client_busy": (end[0] - start[0]) / (end[1] - start[1])}

    async def latency(self, path, rate, seconds=None):
        output = await run(self.options.oha, "--no-tui", "--output-format", "json", "-c", "256", "-q", str(int(rate)), "--latency-correction",
                           "-z", f"{seconds or self.options.seconds}s", *self.headers, self.url + path)
        result = json.loads(output)
        p = result["latencyPercentiles"]
        return {"rate": result["summary"]["requestsPerSec"], "p50": p["p50"] * 1000, "p99": p["p99"] * 1000, "p99.9": p["p99.9"] * 1000,
                "max": result["summary"]["slowest"] * 1000, "status": result["statusCodeDistribution"], "errors": result["errorDistribution"]}

    async def ready(self):
        """Every worker must listen, or the first connections would all go to one."""
        for _ in range(200):
            try:
                _, writer = await asyncio.open_connection(self.options.server, PORT)
                writer.close()
                break
            except OSError:
                await asyncio.sleep(0.05)
        await asyncio.sleep(3)

    async def connections(self, count):
        opened = []
        for start in range(0, count, 200):
            opened += await asyncio.gather(*(asyncio.open_connection(self.options.server, PORT) for _ in range(min(200, count - start))))
        return opened

    async def get(self, reader, writer, path):
        writer.write(f"GET {path} HTTP/1.1\r\nHost: a\r\n\r\n".encode())
        head = await reader.readuntil(b"\r\n\r\n")
        length = re.search(rb"(?i)content-length: (\d+)", head)
        await reader.readexactly(int(length[1]) if length else 0)
        return int(head[9:12])

    # --- Speed and memory ---

    async def speed(self, base):
        r = {"idle": await self.remote.ask("stats")}
        await self.highest("/files/1k")
        r["file"] = await self.highest("/files/1k")
        r["kept"] = await self.highest("/kept/1k")
        base = base or r["kept"]["rate"]
        r["at_50"] = await self.latency("/kept/1k", base * 0.5)
        r["at_75"] = await self.latency("/kept/1k", base * 0.75)
        r["cached"] = await self.highest("/cached/page")
        r["proxied"] = await self.highest("/proxy/page")
        r["new_connections"] = await self.highest("/kept/1k", ["-H", "Connection: close"])
        r["after_load"] = await self.remote.ask("stats")
        # The first request comes at once: a connection without one is closed after a while. Clients
        # use ports again that are still closing, so some connections take seconds to open.
        clients, r["idle_10k_refused"] = [], 0
        for _ in range(20):
            new = await self.connections(500)
            answers = await asyncio.gather(*(self.get(*c, "/files/1k") for c in new), return_exceptions=True)
            r["idle_10k_refused"] += sum(isinstance(a, (OSError, EOFError)) for a in answers)
            clients += new
        await asyncio.sleep(2)
        r["idle_10k"] = await self.remote.ask("stats")
        for _, writer in clients:
            writer.transport.abort()
        return r, base

    # --- What several processes know about each other ---

    async def shared_state(self, counter):
        r = {}
        limited = await self.latency("/limited/1k", 2000, seconds=10)
        r["limit_passed_per_second"] = limited["status"].get("200", 0) / 10

        counter.seen.clear()
        counter.delay = 0.3
        clients = await self.connections(1000)
        misses = []
        for i in range(5):
            await asyncio.gather(*(self.get(*c, f"/counted/same/{i}") for c in clients))
            misses.append(counter.seen.get(f"/counted/same/{i}", 0))
        r["requests_for_1000_misses"] = misses

        # 3,000 pages, 30,000 requests. The same order for every model.
        counter.seen.clear()
        counter.delay = 0
        before = await self.remote.ask("stats")
        order = random.Random(1)
        pages = [[f"/counted/page/{order.randrange(3000)}" for _ in range(100)] for _ in range(300)]

        async def visit(client, paths):
            for path in paths:
                await self.get(*client, path)

        began = time.perf_counter()
        await asyncio.gather(*(visit(c, p) for c, p in zip(clients, pages)))
        r["visit_seconds"] = time.perf_counter() - began
        after = await self.remote.ask("stats")
        r["backend_requests"], r["different_pages"] = sum(counter.seen.values()), len(counter.seen)
        r["cache_disk"] = after["disk"] - before["disk"]
        r["cache_memory"] = after["private"] - before["private"]

        for _, writer in clients:
            writer.transport.abort()

        # New ones: the step before can take longer than an idle connection may stay open.
        clients = await self.connections(400)
        counter.peak, counter.delay = 0, 0.02
        await asyncio.gather(*(visit(c, ["/narrow/x"] * 5) for c in clients))
        r["peak_with_max_conns_8"] = counter.peak
        for _, writer in clients:
            writer.transport.abort()
        return r

    # --- Crash and reload ---

    async def disturbance(self, command):
        """400 clients that ask ten times a second and connect again when they are cut off."""
        lost = failed = good = 0
        refused = []
        ending = False

        async def visitor():
            nonlocal lost, failed, good
            client = None
            while not ending:
                began = time.perf_counter()
                try:
                    client = client or await asyncio.wait_for(asyncio.open_connection(self.options.server, PORT), 5)
                except (OSError, asyncio.TimeoutError):
                    refused.append(time.perf_counter())
                    await asyncio.sleep(0.02)
                    continue
                try:
                    if await asyncio.wait_for(self.get(*client, "/files/1k"), 5) == 200:
                        good += 1
                    else:
                        failed += 1
                except (OSError, asyncio.IncompleteReadError, asyncio.TimeoutError):
                    lost += 1
                    client[1].transport.abort()
                    client = None
                    continue
                await asyncio.sleep(max(0, 0.1 - (time.perf_counter() - began)))
            if client:
                client[1].transport.abort()

        visitors = [asyncio.create_task(visitor()) for _ in range(400)]
        await asyncio.sleep(3)
        at = time.perf_counter()
        answer = await self.remote.ask(command)
        await asyncio.sleep(4)
        ending = True
        await asyncio.gather(*visitors)
        return {**answer, "connections_lost": lost, "wrong_answers": failed, "good": good, "out_for_ms": (max(refused) - at) * 1000 if refused else 0}


async def measure(options):
    import resource
    resource.setrlimit(resource.RLIMIT_NOFILE, (min(100_000, resource.getrlimit(resource.RLIMIT_NOFILE)[1]),) * 2)
    remote = Remote(*await asyncio.open_connection(options.server, CONTROL))
    info = await remote.ask("info")
    cores = info["processors"]
    models = {"one": 1, "one_again": 1, f"{cores // 4}_workers": max(cores // 4, 2), f"{cores}_workers": cores}
    models = {n: c for n, c in models.items() if not options.models or n in options.models}
    print(json.dumps({"info": info, "models": models, "seconds": options.seconds}), flush=True)

    folder = tempfile.mkdtemp(prefix="nws-backend-")
    for name in ("conf", "logs"):
        os.mkdir(os.path.join(folder, name))
    with open(os.path.join(folder, "conf", "netwebserver.conf"), "w", encoding="utf-8") as f:
        f.write(f"audit_log off; http {{ access_log off; connections_per_client 0; keepalive_requests 100000000; server {{ listen {options.listen}:{BACKEND}; "
                f"location / {{ return 200 \"{'x' * 1024}\"; }} }} }}")
    backend = subprocess.Popen([os.path.abspath(options.program), "-p", folder])
    counter = Counter()
    counted = await asyncio.start_server(counter.serve, options.listen, COUNTER, backlog=4096)
    tool = Measure(remote, options)
    base = None
    try:
        with open(options.output, "a", encoding="utf-8") as output:
            for number in range(options.rounds):
                # Another order each time, so that a slow minute does not always hit the same one.
                names = list(models)
                names = names[number % len(names):] + names[:number % len(names)]
                if number == 0:
                    names = list(models)
                for name in names:
                    async def step(kind, work):
                        await remote.ask("start", models[name])
                        await tool.ready()
                        result = await work
                        stopped = await remote.ask("stop")
                        line = json.dumps({"round": number, "model": name, "kind": kind, "result": result, "stopped": stopped})
                        output.write(line + "\n")
                        output.flush()
                        print(line[:options.width], flush=True)

                    async def speed():
                        nonlocal base
                        result, base = await tool.speed(base)
                        return result

                    if "speed" in options.parts:
                        await step("speed", speed())
                    if name != "one_again" and number < options.rounds_of_state:
                        if "state" in options.parts:
                            await step("state", tool.shared_state(counter))
                        if "crash" in options.parts:
                            await step("crash", tool.disturbance("crash"))
                            await step("reload", tool.disturbance("reload"))
    finally:
        backend.kill()
        backend.wait()
        counted.close()
        shutil.rmtree(folder, ignore_errors=True)


# --- The report ---

def report(options):
    lines = [json.loads(l) for f in options.files for l in open(f, encoding="utf-8")]
    names = list(dict.fromkeys(l["model"] for l in lines))

    def values(kind, name, path):
        found = []
        for line in lines:
            if line["kind"] == kind and line["model"] == name:
                value = line["result"]
                for part in path.split("/"):
                    value = value.get(part) if value else None
                if value is None:
                    # An older file, from before this was measured.
                    continue
                found += value if isinstance(value, list) else [value]
        return found

    def table(kind, rows):
        used = [n for n in names if any(l["kind"] == kind and l["model"] == n for l in lines)]
        print("| | " + " | ".join(n.replace("_", " ") for n in used) + " |")
        print("|---|" + "---:|" * len(used))
        for title, path, scale, digits in rows:
            cells = []
            for name in used:
                v = [x * scale for x in values(kind, name, path)]
                cells.append(f"{statistics.median(v):,.{digits}f} ({min(v):,.{digits}f} to {max(v):,.{digits}f})" if v else "")
            print(f"| {title} | " + " | ".join(cells) + " |")
        print()

    mb = 1 / (1 << 20)
    print("Median, with the lowest and highest in brackets.\n")
    scenarios = (("Files", "file"), ("Files kept open", "kept"), ("From the cache", "cached"), ("Proxied", "proxied"), ("New connection each", "new_connections"))
    table("speed", [
        *((f"{t}, requests/s", f"{p}/rate", 1, 0) for t, p in scenarios),
        *((f"{t}, processor time per request, us", f"{p}/cpu_us", 1, 1) for t, p in scenarios),
        *((f"{q} at {r} % load, ms", f"at_{r}/{q}", 1, 2) for r in (50, 75) for q in ("p50", "p99", "p99.9", "max")),
        ("Memory after start, MB", "idle/private", mb, 1),
        ("Memory after load, MB", "after_load/private", mb, 1),
        ("Memory with 10,000 idle connections, MB", "idle_10k/private", mb, 1),
        ("Refused of 10,000 connections", "idle_10k_refused", 1, 0),
        ("Threads after load", "after_load/threads", 1, 0),
        ("Load machine busy (files), %", "file/client_busy", 100, 0),
        *((f"Failed requests ({p})", f"{p}/failed", 1, 0) for _, p in scenarios),
    ])
    table("state", [
        ("Requests/s that a limit of 100 lets through", "limit_passed_per_second", 1, 0),
        ("Requests to the backend for 1,000 misses at once", "requests_for_1000_misses", 1, 0),
        ("Requests to the backend for 3,000 pages, asked for 30,000 times", "backend_requests", 1, 0),
        ("Seconds until all were answered", "visit_seconds", 1, 1),
        ("Disk for them, MB", "cache_disk", mb, 1),
        ("Connections with max_conns=8", "peak_with_max_conns_8", 1, 0),
    ])
    for kind, title in (("crash", "One process is killed, with 400 clients connected"), ("reload", "Reload, with 400 clients connected")):
        print(title + "\n")
        table(kind, [("Clients cut off", "connections_lost", 1, 0), ("New connections refused for up to, ms", "out_for_ms", 1, 0),
                     ("Wrong answers", "wrong_answers", 1, 0), *([("Seconds until all have it", "seconds", 1, 2)] if kind == "reload" else [])])
    # In "state" the limit is reached on purpose.
    noisy = [l for l in lines if l["kind"] != "state" and l["stopped"].get("errors")]
    print(f"Runs with something in the error log: {len(noisy)}")
    for line in noisy[:5]:
        print(f"    {line['model']} {line['kind']}: {line['stopped']['sample'][:200]!r}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    roles = parser.add_subparsers(dest="role", required=True)
    one = roles.add_parser("serve", help="on the server machine")
    one.add_argument("--program", required=True)
    one.add_argument("--listen", required=True, help="address of this machine")
    one.add_argument("--client", required=True, help="address of the load machine; no other may give commands")
    two = roles.add_parser("measure", help="on the load machine (Linux)")
    two.add_argument("--program", required=True, help="netwebserver, as the server behind the proxy")
    two.add_argument("--server", required=True)
    two.add_argument("--listen", required=True, help="address of this machine")
    two.add_argument("--output", required=True)
    two.add_argument("--oha", default="oha")
    two.add_argument("--rounds", type=int, default=5)
    two.add_argument("--rounds-of-state", type=int, default=3)
    two.add_argument("--seconds", type=int, default=10)
    two.add_argument("--parts", nargs="+", default=["speed", "state", "crash"])
    two.add_argument("--models", nargs="+", help="only these")
    two.add_argument("--width", type=int, default=160)
    three = roles.add_parser("report")
    three.add_argument("files", nargs="+")
    options = parser.parse_args()
    if options.role == "report":
        report(options)
    else:
        signal.signal(signal.SIGTERM, lambda *_: sys.exit(1))
        asyncio.run((serve if options.role == "serve" else measure)(options))


main()
