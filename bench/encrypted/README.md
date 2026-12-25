# Encrypted connections

Measures TLS and QUIC of a server next to nginx, from another machine. The question was whether .NET's `SslStream` and `System.Net.Quic` are good enough, or whether OpenSSL and MsQuic should be called directly. The results are in [encrypted-connections.md](../../docs/benchmarks/encrypted-connections.md), and checks with real browsers in [tests/browsers](../../tests/browsers/README.md).

| Case | What happens |
|---|---|
| `new`, `resumed` | Each connection makes one request and closes. A resumed one continues the TLS session of the one before |
| `1 KB`, `50 MB` | Requests on connections that stay open, with `wrk` |
| `idle` | Memory for connections that have made one request and wait |
| `flood` | Clients start handshakes, let the server sign, and give up. Meanwhile a normal visitor connects 50 times a second |
| `HTTP/2`, `HTTP/3`, `new, QUIC` | The same over the newer versions, with `nws-quicload` |

Processor time is that of the server processes alone, read on the server machine before and after each case.

## Running it

Use two machines on a private network. The load machine runs Linux and needs Python 3.10, `wrk`, and for HTTP/3 `libmsquic`. The server machine needs Python 3.10, on Windows with the package `psutil`.

Start the servers under test with the same certificate, the same number of processors, and the same folder with the files `1k.bin` and `big.bin` (`tests/browsers/backend.py` writes them). Then:

```
# Server machine: tells the load machine, and nobody else, what the servers use
python3 encrypted.py serve --listen ADDRESS-OF-SERVER --client ADDRESS-OF-LOAD --subject ours=PROCESS-ID --subject nginx=PROCESS-ID

# Load machine: the port of each server for HTTP/1.1, then the same for HTTP/2 and HTTP/3
python3 encrypted.py measure --server ADDRESS --name server.test --authority ca.pem \
    --subject ours=9443 --subject nginx=1843 --idle 10000 --output linux.jsonl
python3 encrypted.py measure --server ADDRESS --name server.test --authority ca.pem --quic ./nws-quicload \
    --subject ours=443 --subject nginx=1443 --output linux.jsonl

python3 encrypted.py report linux.jsonl
```

`--tls12` is for servers without TLS 1.3. `--only` measures some cases again. On the load machine, `ulimit -n 100000` allows enough connections. Its range of ports (`net.ipv4.ip_local_port_range`) must not be widened below 32768 for QUIC: MsQuic drops packets from ports that are known from reflection attacks, such as 1900, 5353 and 11211, and those connections would hang. `nws-quicload` is built with

```
dotnet publish bench/NETWebServer.Bench.Quic -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true
```
