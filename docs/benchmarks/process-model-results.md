# One process or several: tests and results

Results of 25 December 2026. The question is decision D2: should NETWebServer stay **one process with many threads**, or become several worker processes behind one port, as nginx is?

## Result

**Decision: one process with many threads,** confirmed by the project owner on 25 December 2026. The rule set before the test was: keep one process unless workers are clearly more secure or efficient **and** limits stay accurate. Limits do not stay accurate, and workers do the same work with about the same processor time and much more memory.

| | One process | Several workers |
|---|---|---|
| Limits and `max_conns` | **As configured** | Multiplied by up to the number of workers |
| Cache | **Every page is fetched and stored once** | Up to once for each worker |
| Memory | **28 to 33 MB** after load | 39 to 48 MB with 2 workers, 120 to 144 MB with 8 |
| Processor time per request | About equal | About equal; less for small files on Windows |
| Highest rate | | **Up to 19 % higher on Linux**; small files on Windows twice as high with 2 workers |
| Slow answers at 75 % load | 8.8 ms on Linux, 20.6 ms on Windows | **About 4 to 5 ms** |
| A crash | Cuts off every client; new ones are refused for up to 0.08 s | **Cuts off only the clients of that worker** |
| Reload | Nobody is cut off | Nobody is cut off |

Workers have two real advantages: a crash affects fewer clients, and answers are steadier under high load. The second is worth working on inside the one process, see [What to improve](#what-to-improve-in-the-one-process).

To repeat the test on other machines, see [bench/process-model](../../bench/process-model/README.md).

## How it was tested

- **Three models:** one process; 2 workers with 4 processors each; 8 workers with 1 processor each. One process was measured twice, and the difference between the two is noise.
- **Workers** are the same program with a small change that lets several processes accept connections on one port. Each has its own limits, balancer state, connections to other servers and cache. That is less than nginx offers, which shares limits and the cache index between workers in shared memory.
- **Machines:** two servers with 8 processors (Xeon E5-2650 v4), one with Ubuntu 26.04 and one with Windows Server 2019. A third machine with Ubuntu 26.04 sent the requests and was also the server behind the proxy.
- **Speed** was measured in 5 rounds and everything else in 3, with the order of the models changed each round. Tables show the median.

## Speed

Requests per second with 256 connections:

| Linux | One | One again | 2 workers | 8 workers |
|---|---:|---:|---:|---:|
| 1 KB file | 83,550 | 82,890 | 87,393 | 89,859 |
| The same with `open_file_cache` | 129,089 | 124,731 | 151,123 | 153,861 |
| Page from the cache | 132,252 | 132,474 | 137,125 | 135,920 |
| Proxied | 59,268 | 59,315 | 69,065 | 69,194 |
| New connection for each request | 38,244 | 38,333 | 40,526 | 37,454 |

| Windows | One | One again | 2 workers | 8 workers |
|---|---:|---:|---:|---:|
| 1 KB file | 5,522 | 5,503 | 10,950 | 4,502 |
| The same with `open_file_cache` | 69,657 | 68,294 | 70,588 | 62,457 |
| Page from the cache | 95,574 | 95,234 | 93,629 | 86,614 |
| Proxied | 43,164 | 43,075 | 44,022 | 42,343 |
| New connection for each request | 11,429 | 11,428 | 10,885 | 9,791 |

- **Workers on Linux are faster because they use the whole machine, not because they work less.** Processor time per request is within about 3 % for kept connections. One process leaves up to 1.5 of the 8 processors unused at full load.
- **Opening files is the slow part on Windows.** Windows and its virus protection, which stayed on, limit it. `open_file_cache` makes small files about 12 times faster in one process, and then workers give nothing.
- **With 8 workers on Windows some requests timed out** in every round, 62 to 126 of them, for files with `open_file_cache`. No other combination had a failed request.

Processor time per request in microseconds:

| | One, Linux | 2 workers | 8 workers | One, Windows | 2 workers | 8 workers |
|---|---:|---:|---:|---:|---:|---:|
| 1 KB file | 91.3 | 90.3 | 88.8 | 639.4 | 525.3 | 411.8 |
| The same with `open_file_cache` | 51.8 | 52.1 | 51.8 | 82.2 | 86.5 | 94.2 |
| Page from the cache | 57.0 | 57.8 | 58.6 | 60.8 | 61.5 | 66.7 |
| Proxied | 114.0 | 113.2 | 115.1 | 125.0 | 127.8 | 133.7 |
| New connection | 176.4 | 182.3 | 206.4 | 257.1 | 246.7 | 260.8 |

## Response times

Files with `open_file_cache`, at a fixed rate that is the same for every model: 50 and 75 % of what one process reached. In milliseconds:

| | One | One again | 2 workers | 8 workers |
|---|---:|---:|---:|---:|
| Linux, 50 %: median | 0.93 | 0.95 | 0.81 | 0.75 |
| Linux, 50 %: 99 % are faster than | 3.16 | 3.10 | 2.68 | 2.49 |
| Linux, 75 %: median | 2.36 | 2.32 | 1.13 | 0.93 |
| Linux, 75 %: 99 % are faster than | 8.77 | 8.64 | 4.15 | 3.86 |
| Windows, 50 %: median | 0.99 | 1.01 | 0.94 | 0.89 |
| Windows, 50 %: 99 % are faster than | 13.17 | 12.98 | 2.34 | 2.65 |
| Windows, 75 %: median | 1.25 | 1.25 | 1.30 | 1.44 |
| Windows, 75 %: 99 % are faster than | 20.58 | 20.15 | 4.92 | 4.56 |
| Windows, 75 %: slowest | 32 | 28 | 20 | 76 |

At 75 % the workers have more room left on Linux, because their highest rate is higher.

## Memory

Private memory of all processes together, in MB:

| | One, Linux | 2 workers | 8 workers | One, Windows | 2 workers | 8 workers |
|---|---:|---:|---:|---:|---:|---:|
| After the start | 12.7 | 11.7 | 43.3 | 5.7 | 11.3 | 44.1 |
| After load | 32.7 | 39.3 | 119.8 | 28.3 | 47.9 | 143.5 |
| With 10,000 idle connections | 45.6 | 50.1 | 123.7 | 47.3 | 65.4 | 163.8 |

## Limits and the cache

| | One | 2 workers | 8 workers |
|---|---:|---:|---:|
| Requests per second that a limit of 100 lets through, Linux | 98 | 188 | 423 |
| The same, Windows | 96 | 188 | 625 |
| Connections to a server with `max_conns=8` | 8 | 16 | 64 |
| Requests to the server behind when 1,000 clients ask for one new page at once | 1 | 2 | 8 |
| Requests to it for 3,000 pages, each asked for 10 times, Linux | 3,000 | 5,914 | 15,671 |
| The same, Windows | 3,000 | 5,960 | 17,102 |
| Seconds until all were answered, Linux | 1.9 | 2.0 | 2.7 |
| The same, Windows | 8.3 | 16.0 | 105.8 |
| Disk for the 3,000 pages, MB, Linux | 12.3 | 24.2 | 64.0 |

**This is a security matter, not only one of waste.** A limit against password guessing that lets through six times as many attempts is not the limit the administrator set. Dividing it by the number of workers is no answer: a single client on a kept connection always reaches the same worker and would then get only an eighth.

## Crash and reload

One process was killed while 400 clients asked ten times a second:

| | One | 2 workers | 8 workers |
|---|---:|---:|---:|
| Clients cut off, Linux | 400 | 166 | 44 |
| Clients cut off, Windows | 400 | 197 | 50 |
| New connections refused for up to, Linux | 33 ms | 0 | 0 |
| New connections refused for up to, Windows | 74 ms | 0 | 0 |

The program that restarts the process did so within 10 ms. systemd and the Windows service manager can take longer. After a crash, one process also starts with empty limits.

A reload cut off nobody and refused nobody in any model.

## What a change would cost

Moving to workers without losing accurate limits means shared memory between processes for limits, balancer state, health checks, sticky sessions, the cache index and the lock for new pages, plus one owner for the log, the metrics and the control commands. Shared memory needs code that a faulty worker cannot use to damage the others. That touches Store, Upstream, Cache, Logging and the server program, and all tests of these. It is about as much work as M4 and M5 together, and it adds a kind of code this project has avoided so far.

## What to improve in the one process

- **Unused processors and slow answers on Linux.** More network threads for .NET (2 and 4 instead of 1) were tried in two rounds: the highest rate did not rise, and 99 % of answers were faster than 5.0 to 7.2 ms instead of 8.2. The cause is still open. It belongs to the performance work of M10.
- **Slow answers on Windows with `open_file_cache`.** The end of a file read waits in line behind other work. Pages from memory do not have this problem.
- **Storing pages in the cache on Windows** takes about 2.5 ms each.

## Faults that this test found

All are fixed, and the results above are from after the fixes.

- On a busy Windows server a new client could wait up to 5 seconds, because accepting connections stood in line behind other work.
- On Windows the queue for new connections was shorter than configured.
- On Windows a limit of 100 requests per second let only 64 through, because the clock advanced in steps of 16 ms.
- A client whose next request was always there already could keep a processor to itself.

## Limits of these results

- **All machines were virtual.** Whether they shared a physical computer is not known. Compare the models with each other, not these numbers with those of other servers.
- **Pauses for garbage collection were not measured separately.** They are part of the response times.
- **Only plain HTTP/1.1 was tested,** without TLS.
