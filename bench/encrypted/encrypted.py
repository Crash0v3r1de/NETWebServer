#!/usr/bin/env python3
"""Measures encrypted connections against servers on another machine. See README.md."""
import argparse, http.server, json, multiprocessing as mp, os, re, socket, ssl, statistics, subprocess, sys, time, urllib.request

VERSIONS = {"1.2": ssl.TLSVersion.TLSv1_2, "1.3": ssl.TLSVersion.TLSv1_3}


# ---- Server machine: processor time and memory of the servers under test ----

def usage(pids):
    if sys.platform == "win32":
        import psutil
        found = [p for pid in pids for p in [psutil.Process(pid), *psutil.Process(pid).children(recursive=True)]]
        return {"cpu": sum(sum(p.cpu_times()[:2]) for p in found), "memory": sum(p.memory_info().private for p in found)}
    found = list(pids)
    for entry in os.listdir("/proc"):
        if entry.isdigit() and int(entry) not in found:
            try:
                if int(open(f"/proc/{entry}/stat").read().rsplit(")", 1)[1].split()[1]) in pids:
                    found.append(int(entry))
            except OSError:
                pass
    cpu = memory = 0
    for pid in found:
        fields = open(f"/proc/{pid}/stat").read().rsplit(")", 1)[1].split()
        cpu += (int(fields[11]) + int(fields[12])) / os.sysconf("SC_CLK_TCK")
        memory += int(re.search(r"^Pss:\s+(\d+)", open(f"/proc/{pid}/smaps_rollup").read(), re.M)[1]) * 1024
    return {"cpu": cpu, "memory": memory}


def serve(args):
    subjects = {name: [int(pid)] for name, pid in (s.split("=") for s in args.subject)}

    class Agent(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            pids = subjects.get(self.path[1:]) if self.client_address[0] in args.client else None
            data = json.dumps(usage(pids)).encode() if pids else b"{}"
            self.send_response(200 if pids else 404)
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def log_message(self, *_):
            pass

    http.server.ThreadingHTTPServer((args.listen, 18079), Agent).serve_forever()


# ---- Load machine ----

def context(version, authority):
    c = ssl.create_default_context(cafile=authority)
    c.minimum_version = c.maximum_version = VERSIONS[version]
    c.set_alpn_protocols(["http/1.1"])
    return c


def connect(address):
    s = socket.create_connection(address, timeout=20)
    s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
    return s


def visitor(address, name, version, authority, resume, end, queue):
    """New connections one after the other, each with one request."""
    c, session, times, reused, errors = context(version, authority), None, [], 0, 0
    request = f"GET /1k.bin HTTP/1.1\r\nHost: {name}\r\nConnection: close\r\n\r\n".encode()
    while time.monotonic() < end:
        try:
            start = time.perf_counter()
            with c.wrap_socket(connect(address), server_hostname=name, session=session if resume else None) as s:
                times.append((time.perf_counter() - start) * 1000)
                reused += s.session_reused
                s.sendall(request)
                size = 0
                while data := s.recv(65536):
                    size += len(data)
                errors += size < 1024
                session = s.session
        except OSError:
            errors += 1
    queue.put((times, reused, errors))


def hello(address, name, version, authority):
    """The first message of a handshake, as bytes."""
    incoming, outgoing = ssl.MemoryBIO(), ssl.MemoryBIO()
    try:
        context(version, authority).wrap_bio(incoming, outgoing, server_hostname=name).do_handshake()
    except ssl.SSLWantReadError:
        return outgoing.read()


def attacker(address, name, version, authority, _, end, queue):
    """Starts handshakes, so that the server signs, and gives up after its answer."""
    first, count, errors = hello(address, name, version, authority), 0, 0
    while time.monotonic() < end:
        try:
            with connect(address) as s:
                s.sendall(first)
                count += 1 if s.recv(65536) else 0
        except OSError:
            errors += 1
    queue.put(([0] * count, 0, errors))


def many(work, processes, seconds, *args):
    queue, end = mp.Queue(), time.monotonic() + seconds
    workers = [mp.Process(target=work, args=(*args, end, queue)) for _ in range(processes)]
    for w in workers:
        w.start()
    return workers, queue


def collect(workers, queue):
    results = [queue.get(timeout=120) for _ in workers]
    for w in workers:
        w.join()
    return sorted(t for r in results for t in r[0]), sum(r[1] for r in results), sum(r[2] for r in results)


class Subject:
    def __init__(self, args, name, port):
        self.args, self.name, self.address = args, name, (args.server, port)
        self.url = f"https://{args.name}:{port}"

    def usage(self):
        with urllib.request.urlopen(f"http://{self.args.server}:18079/{self.name}", timeout=20) as r:
            return json.load(r)

    def measured(self, action):
        before, start = self.usage(), time.monotonic()
        result = action()
        after, seconds = self.usage(), time.monotonic() - start
        return result, after["cpu"] - before["cpu"], seconds, after["memory"]

    def visits(self, version, resume):
        a = self.args
        (times, reused, errors), cpu, seconds, _ = self.measured(lambda: collect(*many(visitor, a.processes, a.seconds, self.address, a.name, version, a.authority, resume)))
        return {"rate": len(times) / a.seconds, "cpu_us": cpu * 1e6 / len(times), "cpus": cpu / seconds, "p50_ms": statistics.median(times), "p99_ms": times[int(len(times) * .99)], "reused": reused / len(times), "errors": errors}

    def wrk(self, path, connections):
        a = self.args
        out, cpu, seconds, memory = self.measured(lambda: subprocess.run(["wrk", "-t8", f"-c{connections}", f"-d{a.seconds}", "--latency", self.url + path], capture_output=True, text=True, timeout=a.seconds + 60).stdout)
        requests, size, unit = re.search(r"(\d+) requests in [\d.]+s, ([\d.]+)(\w+) read", out).groups()
        size = float(size) * {"KB": 1e3, "MB": 1e6, "GB": 1e9}[unit] * {"KB": 1.024, "MB": 1.048576, "GB": 1.073741824}[unit]
        p99, scale = re.search(r"99%\s+([\d.]+)(us|ms|s)", out).groups()
        errors = re.search(r"Socket errors: (.*)", out)
        return {"rate": int(requests) / a.seconds, "mb_s": size / 1e6 / a.seconds, "cpu_us": cpu * 1e6 / int(requests), "cpu_s_gb": cpu / (size / 1e9), "cpus": cpu / seconds, "p99_ms": float(p99) * {"us": .001, "ms": 1, "s": 1000}[scale], "memory_mb": memory / 1e6, "errors": errors[1] if errors else 0}

    def http(self, mode, version, path, connections, streams):
        a = self.args
        out, cpu, seconds, memory = self.measured(lambda: json.loads(subprocess.run([a.quic, mode, self.url + path, version, str(connections), str(streams), str(a.seconds), a.authority], capture_output=True, text=True, timeout=a.seconds + 90).stdout))
        count, size = out["count"], out["bytes"]
        result = {"rate": count / out["seconds"], "mb_s": size / 1e6 / out["seconds"], "cpu_us": cpu * 1e6 / count, "cpus": cpu / seconds, "p50_ms": out["p50_ms"], "p99_ms": out["p99_ms"], "memory_mb": memory / 1e6, "errors": out["errors"]}
        return {**result, **({"cpu_s_gb": cpu / (size / 1e9)} if size else {}), **({"first_error": out["first_error"]} if out["errors"] else {})}

    def http_idle(self, version, count):
        a, before = self.args, self.usage()["memory"]
        with subprocess.Popen([a.quic, "idle", self.url + "/1k.bin", version, str(count), "1", "20", a.authority], stdout=subprocess.PIPE, text=True) as client:
            opened = json.loads(client.stdout.readline())["open"]
            time.sleep(5)
            added = self.usage()["memory"] - before
        return {"open": opened, "added_mb": added / 1e6, "kb_each": added / 1024 / max(1, opened)}

    def idle(self, count):
        """Memory for connections that have made one request and wait."""
        before, open_, c = self.usage()["memory"], [], context("1.2" if self.args.tls12 else "1.3", self.args.authority)
        request = f"GET /1k.bin HTTP/1.1\r\nHost: {self.args.name}\r\n\r\n".encode()
        try:
            for _ in range(count):
                s = c.wrap_socket(connect(self.address), server_hostname=self.args.name)
                open_.append(s)
                s.sendall(request)
                while not s.recv(65536).endswith(self.args.end):
                    pass
            time.sleep(5)
            memory = self.usage()["memory"]
        finally:
            for s in open_:
                s.close()
        time.sleep(5)
        return {"before_mb": before / 1e6, "added_mb": (memory - before) / 1e6, "kb_each": (memory - before) / 1024 / count, "after_mb": self.usage()["memory"] / 1e6}

    def flood(self, version):
        """What a normal visitor sees while others start handshakes and give up."""
        a, times, errors = self.args, [], 0
        c = context(version, a.authority)

        def action():
            nonlocal errors
            workers, queue = many(attacker, a.processes, a.seconds, self.address, a.name, version, a.authority, None)
            end = time.monotonic() + a.seconds - 1
            time.sleep(.5)
            while time.monotonic() < end:
                try:
                    start = time.perf_counter()
                    with c.wrap_socket(connect(self.address), server_hostname=a.name) as s:
                        s.sendall(f"GET /1k.bin HTTP/1.1\r\nHost: {a.name}\r\nConnection: close\r\n\r\n".encode())
                        while s.recv(65536):
                            pass
                    times.append((time.perf_counter() - start) * 1000)
                except OSError:
                    errors += 1
                time.sleep(.02)
            return collect(workers, queue)
        (count, _, failed), cpu, seconds, memory = self.measured(action)
        times.sort()
        return {"rate": len(count) / a.seconds, "cpu_us": cpu * 1e6 / max(1, len(count)), "cpus": cpu / seconds, "visitor_p50_ms": statistics.median(times), "visitor_p99_ms": times[int(len(times) * .99)], "visitor_errors": errors, "attacker_errors": failed, "memory_mb": memory / 1e6}


def measure(args):
    with urllib.request.urlopen(urllib.request.Request(f"https://{args.name}:{args.subject[0].split('=')[1]}/1k.bin"), context=context("1.2", args.authority)) as r:
        args.end = r.read()[-8:]
    subjects = [Subject(args, name, int(port)) for name, port in (s.split("=") for s in args.subject)]
    versions = ["1.2"] if args.tls12 else ["1.3", "1.2"]
    if args.quic:
        cases = [(f"HTTP/{v}, 1 KB, 16 connections with 16 requests", lambda s, v=v: s.http("load", v, "/1k.bin", 16, 16)) for v in ("2.0", "3.0")]
        cases += [(f"HTTP/{v}, 50 MB, 8 connections", lambda s, v=v: s.http("load", v, "/big.bin", 8, 1)) for v in ("2.0", "3.0")]
        cases += [("new, QUIC", lambda s: s.http("new", "3.0", "/", 64, 1))]
    else:
        cases = [(f"{kind}, TLS {v}", lambda s, v=v, resume=kind == "resumed": s.visits(v, resume)) for v in versions for kind in ("new", "resumed")]
        cases += [("1 KB, 64 connections", lambda s: s.wrk("/1k.bin", 64)), ("50 MB, 16 connections", lambda s: s.wrk("/big.bin", 16)),
                  (f"flood, TLS {versions[0]}", lambda s: s.flood(versions[0]))]
    cases = [c for c in cases if re.search(args.only, c[0])]
    with open(args.output, "a") as out:
        def record(case, subject, turn, work):
            try:
                result = work(subject)
            except Exception as e:  # The rest of a long run is worth having.
                result = {"failed": repr(e)}
            print(case, subject.name, json.dumps({k: round(v, 2) if isinstance(v, float) else v for k, v in result.items()}), flush=True)
            out.write(json.dumps({"case": case, "subject": subject.name, "round": turn, **result}) + "\n")
            out.flush()
            time.sleep(2)
        if args.idle:
            for s in subjects:
                record(f"{args.idle} idle", s, 0, lambda s: s.idle(args.idle))
        if args.quic:
            for s in subjects:
                record("1000 idle, HTTP/3", s, 0, lambda s: s.http_idle("3.0", 1000))
        for turn in range(args.rounds):
            for case, work in cases:
                for s in subjects if turn % 2 == 0 else reversed(subjects):
                    record(case, s, turn, work)


def report(args):
    rows = {}
    for line in open(args.file):
        row = json.loads(line)
        for key, value in row.items():
            if key not in ("case", "subject", "round") and isinstance(value, (int, float)):
                rows.setdefault((row["case"], key), {}).setdefault(row["subject"], []).append(value)
    names = sorted({n for values in rows.values() for n in values})
    print("| Case | |", " | ".join(names), "|\n|---|---|" + "---:|" * len(names))
    for (case, key), values in rows.items():
        print(f"| {case} | {key} |", " | ".join(f"{statistics.median(values[n]):,.2f}" if n in values else "" for n in names), "|")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    roles = parser.add_subparsers(required=True)
    p = roles.add_parser("serve", help="on the server machine: answers how much the servers use")
    p.add_argument("--listen", required=True)
    p.add_argument("--client", required=True, action="append", help="address of a load machine")
    p.add_argument("--subject", required=True, action="append", help="NAME=PROCESS-ID; its children count too")
    p.set_defaults(run=serve)
    p = roles.add_parser("measure", help="on the load machine")
    p.add_argument("--server", required=True, help="address of the server machine")
    p.add_argument("--name", required=True, help="host name in the certificate")
    p.add_argument("--authority", required=True, help="PEM file that signed the certificate")
    p.add_argument("--subject", required=True, action="append", help="NAME=PORT")
    p.add_argument("--processes", type=int, default=16)
    p.add_argument("--seconds", type=int, default=10)
    p.add_argument("--rounds", type=int, default=3)
    p.add_argument("--idle", type=int, default=0, help="also measure the memory of this many waiting connections")
    p.add_argument("--tls12", action="store_true", help="the server has no TLS 1.3")
    p.add_argument("--only", default="", help="regular expression for the cases to measure")
    p.add_argument("--quic", help="the program nws-quicload: measures HTTP/2 and HTTP/3 instead of HTTP/1.1")
    p.add_argument("--output", required=True)
    p.set_defaults(run=measure)
    p = roles.add_parser("report", help="a table of the medians")
    p.add_argument("file")
    p.set_defaults(run=report)
    args = parser.parse_args()
    args.run(args)


if __name__ == "__main__":
    main()
