# One process or several

Compares the server as it is, one process with many threads, with several worker processes behind one port, as nginx has them. The question was which of the two the project should build on (decision D2). The results are in [process-model-results.md](../../docs/benchmarks/process-model-results.md).

**Nothing here ships.** `build.sh` and `build.ps1` build the last commit with `shared-listener.patch`, which lets several processes accept connections on one port. Without the environment variable that `processes.py` sets for workers, the patched program does the same as the original.

| Model | Processes | Processors for each |
|---|---|---|
| `one`, `one_again` | 1 | All. Measured twice: the difference between them is noise |
| `2_workers` | One for each 4 processors | 4 |
| `8_workers` | One for each processor | 1 |

The names have the numbers for 8 processors. Every worker is the complete server with its own share of `memory_budget` and `worker_connections`, and its own limits, connections to other servers, and cache folder. On Linux they share the port with `SO_REUSEPORT`. On Windows the supervisor opens the port and gives every worker the socket. There they accept with blocking threads, because two processes cannot use one socket with completion ports.

## Running it

Use two machines on a private network that others cannot reach. The server under test has no limits, and the firewall must let the load machine reach the ports 18079 and 18080. The load machine runs Linux, needs `wrk`, `oha` 1.17 and Python 3.10, and must be reachable for the server machine on 18081 and 18082. The server machine needs Python 3.10, on Windows with the package `psutil`.

```
# Server machine
python3 process-model/processes.py serve --program netwebserver --listen ADDRESS-OF-SERVER --client ADDRESS-OF-LOAD
# Load machine; also needs the folder "requests" next to "process-model"
python3 process-model/processes.py measure --program ./netwebserver --server ADDRESS-OF-SERVER --listen ADDRESS-OF-LOAD --output linux.jsonl
python3 process-model/processes.py report linux.jsonl
```

It takes about 45 minutes. On Linux, raise the limit of open files before (`ulimit -n 100000`).

## What is measured

- **Speed:** the highest rate with 256 connections for a 1 KB file, the same file with `open_file_cache`, a cached page, a proxied page, and a new connection for each request; latency at 50 and 75 % of what one process reached in the first round; processor time per request.
- **Memory:** private memory of all processes together: after the start, after load, and with 10,000 idle connections.
- **Shared state:** a rate limit, `max_conns`, and requests to the server behind the cache.
- **Crash and reload** with 400 clients that ask ten times a second. The supervisor starts a killed process again within 10 ms.
