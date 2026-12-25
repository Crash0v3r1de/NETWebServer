# NETWebServer.Protocols.Dns

DNS messages for looking up addresses: writes queries for A and AAAA records and reads the answers. Bytes in, results out.

- **Input trusted:** none. Anyone on the network path can send an answer.
- **Limits enforced:** name length, length of alias chains, number of addresses. Compressed names can point only backwards, so they always end.
- **An answer must repeat the question.** The caller also checks the ID, and sends each query from a new port.
- **Only records that belong to the asked name are used,** directly or through its aliases. Anything else in the message is ignored, so one name's server cannot give addresses for another name.
- **Must not:** use sockets, files, threads or the clock.
