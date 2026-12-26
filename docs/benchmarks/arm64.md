# arm64: a Raspberry Pi 4 next to nginx

Measured on 26 December 2026 with the `.deb` package of commit `102f05b`, installed as a service.

- **Machine:** Raspberry Pi 4, 4 processors at 1.8 GHz, 4 GB of memory, an SD card, Ubuntu 24.04. nginx 1.24 from Ubuntu with 2 workers.
- **Load:** `h2load` on the same machine. Both servers had processors 0 and 1, and the load and the server behind the proxy had 2 and 3. Median of three runs of 7 seconds. Access logs were on. No request failed.
- **The processor time says more than the requests per second,** because the load came from the same machine and was sometimes the limit.

| | Requests/s | nginx | Processor time | nginx |
|---|---:|---:|---:|---:|
| 1 KB | 9,416 | 14,617 | 213 µs | 134 µs |
| 16 KB | 8,635 | 13,632 | 230 µs | 147 µs |
| 100 KB | 6,699 | 7,465 | 297 µs | 209 µs |
| 1 MB | 1,117 | 1,128 | 1,265 µs | 876 µs |
| 1 KB, `open_file_cache` | 17,346 | 19,045 | 116 µs | 105 µs |
| 404 | 15,256 | 16,503 | 131 µs | 121 µs |
| Proxy, 1 KB | 7,067 | 8,977 | 281 µs | 197 µs |
| HTTPS, 1 KB | 5,187 | 9,225 | 386 µs | 216 µs |
| HTTP/2, 1 KB | 6,831 | 11,954 | 292 µs | 167 µs |
| New TLS connections | 453 | 493 | 3,807 µs | 2,457 µs |

**Memory:** 18 MB at the start and 47 MB after the load. nginx: 11 and 15 MB.

**Slowest requests:** 50 to 160 ms for small files, 7 to 85 ms with nginx.

## The cipher matters most

This processor has no instructions for AES, so ChaCha20 is about ten times as fast. HTTPS with 100 KB:

| Cipher | Requests/s | nginx | Processor time | nginx |
|---|---:|---:|---:|---:|
| AES-256-GCM | 374 | 433 | 5,373 µs | 4,645 µs |
| AES-128-GCM | 463 | 525 | 4,337 µs | 3,816 µs |
| ChaCha20-Poly1305 | 1,040 | 1,504 | 1,935 µs | 1,326 µs |

**The client's order decides,** as with nginx. Before this comparison our server took AES-256 whenever the client offered it. A client that prefers ChaCha20 now gets about 1,050 requests with 100 KB per second instead of 374. For 1 KB it is 5,650 instead of 5,200, because there the cipher is a small part of the work. The first table is from before the change.

HTTP/3 still takes AES-256 first, which MsQuic decides.

## Access logs on a slow disk

At full speed 1,966 lines of the access log were left out, and the error log said so (`E1100`). Our server drops lines when the disk is too slow, so that requests do not wait for it; nginx waits for the disk.

## Tests

The build takes four and a half minutes. All tests pass, also with the native program. One HTTP/3 test needed more than its 30 seconds when other tests ran beside it, and now has more time.
