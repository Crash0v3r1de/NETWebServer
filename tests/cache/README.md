# Tests of the cache against crashes and load

`crash.py` starts the server, sends it many requests that fill the cache, kills it in the middle of that, and starts it again with the same folder. Every answer is compared with what the server behind it sent. It fails if a single byte is wrong.

```
python3 crash.py --server <path to netwebserver> [--rounds 30] [--clients 16]
```

`misses.py` sends many requests for the same response at the same moment. It fails if the server behind the cache gets more than one.

```
python3 misses.py --server <path to netwebserver> [--clients 1000]
```

`conformance.sh` runs the public tests for HTTP caches, https://github.com/http-tests/cache-tests, which are not part of this repository. It fails if a required test fails that `conformance.mjs` does not list as intended. It needs Node.js 22 with the package `undici`, and the ports 8000 and 8002.

```
git clone https://github.com/http-tests/cache-tests
./conformance.sh <path to netwebserver> cache-tests
```

On 2026-12-24 (commit `9cb2113` of the tests) 249 tests passed and 6 required ones failed, all intended. In the results that come with the tests, nginx has 198 and 31. Most optional tests that fail are about storing without being told how long, which this server never does, about storing errors, and about storing parts of a response.

The two Python tests need Python 3.10 or later, and run on Linux and Windows. They put a heavy load on the computer, so run them on a machine that does nothing else.
