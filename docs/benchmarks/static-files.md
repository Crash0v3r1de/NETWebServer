# Static files next to nginx

Measured on 25 December 2026, before and after a change in how files are opened and sent.

- **Load:** `wrk` with 64 connections on a second machine, without encryption, as many requests as possible. Median of three runs of 8 seconds on Linux and two on Windows. Access logs were on.
- **Linux:** Ubuntu 26.04, both servers limited to 4 processors. nginx with 4 workers, `sendfile` and `tcp_nopush`.
- **Windows:** Windows Server 2022 with 4 processors, and antivirus software active. nginx for Windows has only one worker, so its requests per second are not comparable. Its processor time is.

## Processor time for each request

In microseconds, less is better. On Windows without the time of the antivirus software, about 60 to 90 µs here and 120 to 260 µs with nginx.

| | Linux before | Linux now | nginx | Windows before | Windows now | nginx |
|---|---:|---:|---:|---:|---:|---:|
| 1 KB | 93 | **67** | 47 | 518 | **319** | 339 |
| 1 KB, `open_file_cache` | 51 | 49 | 38 | 82 | **69** | 45 |
| 1 KB, folder reached through a link | 93 | **81** | 47 | | | |
| 16 KB | 116 | **73** | 61 | 550 | **342** | 337 |
| 100 KB | 198 | **87** | 63 | 748 | **452** | 409 |
| 1 MB | | 357 | 167 | 2,647 | **1,741** | 1,025 |

## Requests per second

| | Linux before | Linux now | nginx | Windows before | Windows now | nginx, one worker |
|---|---:|---:|---:|---:|---:|---:|
| 1 KB | 42,171 | **58,907** | 84,479 | 5,686 | **7,110** | 2,897 |
| 1 KB, `open_file_cache` | 77,425 | 79,981 | 106,412 | 37,640 | **44,240** | 20,027 |
| 16 KB | 33,934 | **53,941** | 65,298 | 5,363 | **6,867** | 2,901 |
| 100 KB | 19,931 | **44,128** | 53,116 | 4,011 | **6,157** | 2,377 |
| 1 MB | | 5,589 | 5,544 | 1,132 | **1,765** | 914 |

At full load the slowest 1 % of small answers on Linux took 8 ms, and with nginx 1 ms.

## What changed

- **Opening on Linux:** the kernel checks for links while it opens the file (`openat2`). Before, the root folder was opened for every request too, and the real path of both was read back: ten system calls for a small file instead of five now.
- **Opening on Windows:** the place of the root folder is remembered for one second instead of looked up for every request. The real place of each file is still checked.
- **Sending on Linux:** files of more than 4 KB go from the kernel to the socket (`sendfile`) instead of being copied into the server and back.
- **Reading on Windows:** files up to 1 MB no longer take the way over the thread pool.

## What is left

- **Linux:** the rest of the difference is spread over the whole request, about 24 µs in the server itself.
- **Windows:** most of the time is Windows opening the file. Only `open_file_cache` avoids it, and makes small files six times faster. It is off unless you ask for it, as in nginx, because changed files are then seen later.
- **HTTPS, HTTP/2 and HTTP/3** gain from the faster opening, but cannot use `sendfile`.
