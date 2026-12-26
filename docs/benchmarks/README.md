# Comparing the engines

How to run the comparison, and what the results contain. The results so far are in [engine-comparison-results.md](engine-comparison-results.md).

Another test, of one process against several, has its own [tool](../../bench/process-model/README.md) and [results](process-model-results.md). What floods of HTTP/2 frames cost is in [http2-floods.md](http2-floods.md), and gRPC next to nginx in [grpc.md](grpc.md). TLS and QUIC next to nginx, and what browsers make of them, are in [encrypted-connections.md](encrypted-connections.md). Static files next to nginx are in [static-files.md](static-files.md). A Raspberry Pi with arm64 next to nginx is in [arm64.md](arm64.md). What scans and random traffic found is in [security-tests.md](../security-tests.md).

## On one machine, for development

```powershell
.\tools\build\compare-engines.ps1 -Quick                                    # every engine, both forms
.\tools\build\compare-engines.ps1 -Quick -Subjects kestrel,kestrel_again
.\tools\build\compare-engines.ps1 -Security                                 # only malformed requests
```
```bash
./tools/build/compare-engines.sh --quick
./tools/build/compare-engines.sh --quick --subjects kestrel,kestrel_again
./tools/build/compare-engines.sh --security
```

`kestrel_again` is Kestrel under a second name. The difference between the two is the noise of the machine. Reports of quick runs and of runs on one machine say **not valid for decisions**.

## On two machines

**Never on a network that others can reach.** The engines under test have no protection of their own.

1. Build the package: `compare-engines.ps1 -Package` on Windows, `compare-engines.sh --package` on Linux. Copy `artifacts/windows/bench-package` or `artifacts/linux/bench-package` to both machines, from the same commit. It needs no .NET installation.

   The two machines may run different systems: give each the package for its own. Building a package needs `cargo` and `go` for the two load tools; without `cargo` there is no `oha` in the package, and the built-in client does its work. Building it on Windows is the easiest way to get both, so Windows is the safest choice for machine B.
2. On machine A, in the package. Without `-Listen` the script shows the addresses to choose from:

   ```powershell
   .\tools\build\compare-engines.ps1 -Role server -Listen 192.168.1.10 -Client 192.168.1.11
   ```
   ```bash
   ./tools/build/compare-engines.sh --role server --listen 192.168.1.10 --client 192.168.1.11
   ```

   It shows a one-time code, and the firewall commands to allow only machine B and to undo that. It never runs them itself. Ports are 18079 (control) and 18080 (tests).
3. On machine B, check first:

   ```powershell
   .\tools\build\compare-engines.ps1 -Role load -Server 192.168.1.10 -Code <code> -Check
   ```
   ```bash
   ./tools/build/compare-engines.sh --role load --server 192.168.1.10 --code <code> --check
   ```
   This takes about 12 minutes. Go on when it says **READY**. It measured the network, the noise and whether machine B can send on time.
4. The same with `-Estimate` in place of `-Check` shows how long the run takes at the most: about 40 hours for each operating system with our engine, Kestrel and the hybrid in both forms. `-Subjects own,kestrel` leaves one out.
5. The same with neither runs the test. At the end it names the report and the `.zip` to hand over.
6. Machine A: Ctrl+C, then the commands it showed for undoing the firewall change.

With nginx, start the server role with `-Nginx <program>` (`--nginx`).

- **Interrupted?** Give the same command again. The run continues where it stopped.
- **Machine A was restarted?** It has a new code. Use that one; the run still continues.
- **After ten wrong codes** the server role ends.

## Known sources of error

| Source | What happens | What the runner does |
|---|---|---|
| **Security software that inspects HTTP** | Some products on Windows route HTTP through a filter, even between programs on one machine. It rewrites requests, for example two `Host` lines become one, and it can be the slowest part of the whole test. One Windows development machine never got past about 15,000 requests per second, whatever the tool or number of processors | Before measuring, it sends such a request on the load machine, on the server machine and between them. If it does not arrive unchanged, the console and the top of the report say **HTTP traffic is filtered**. The run goes on; you decide what the results are worth |
| Noise from other programs, heat or power saving | Differences that are not real | Compares Kestrel with itself first, and stops a full run above 3% |
| Load machine or network too slow | Every engine looks the same | Throws out runs above 70% of either, runs where the load tool sent late, and runs that did not reach the wanted rate, with the reason |
| Load tools that disagree | An engine can win with one tool and lose with another, because tools send in bursts or one by one | Repeats steps with a second tool and lists the differences over 5% in the report. See [bench](../../bench/README.md#load-tools) |
| WSL and virtual machines | Networking differs from real hardware | Nothing. Do not use them for decisions |

**Results of security suites sent over a filtered path prove nothing,** because the engine never sees the malformed request.

## The results

Each run is a folder in `bench/results/`, and a `.zip` of it to hand over.

| File | Contents |
|---|---|
| `report.md`, `report.html` | The analysis. The HTML has charts and needs no network |
| `summary.csv` | One row per subject, scenario, step and metric |
| `runs.jsonl` | Every measurement, also those thrown out, with the reason |
| `run.json` | Facts about the run |
| `histograms/` | Latency distributions. From `raw` complete, from the other tools the percentiles they give |
| `counters/` | Memory, garbage collection, CPU, threads and connections over time |
| `security/` | Put results of the security suites here as described in its `README.txt` |
| `config/` | The definition and every `subject.conf` used |
| `environment.txt` | Hardware, versions, commit and settings, without user names, machine names or addresses |

Steps are named `max` (as fast as possible), `rate50` (half of the engine's own maximum), `common50` (half of the lowest maximum of all engines, so the same for all), and `_check` for a second tool.

After adding `security/*.csv` or explanations in `why.md`, or for one report over both systems:

```text
bin/nws-bench report FOLDER [FOLDER] [--output FOLDER] [--round 1|2|3]
```

`--round` is the round of the decision rules: 1 for the first test, 2 and 3 after fixes.
