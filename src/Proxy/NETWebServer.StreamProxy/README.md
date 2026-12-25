# NETWebServer.StreamProxy

The TCP proxy: the `stream` block of the configuration, its variables, and the sessions. How to use it: [docs/tcp-proxy.md](../../../docs/tcp-proxy.md).

- **Input trusted:** none. The first bytes of a client are parsed only for the PROXY protocol and for `ssl_preread`, and a message that could be read in two ways is refused.
- **Limits enforced:** connections for each client and zone, a time limit for every wait, 16 KB for the first message of TLS, and one buffer for each direction only while data moves. A slow receiver stops the sender instead of filling memory.
- **A session** (`StreamSession`) goes through the PROXY header, `allow` and `deny`, `limit_conn`, TLS or preread, the choice of a server, and then `Relay`.
- **A session keeps its configuration** until it ends, which can be hours after a reload. `SettingsInUse` tells the host.
- **Shared with the HTTP proxy:** groups of servers, health checks and TLS to servers. Balancing methods that look at requests are not available.
- **Variables** work on a session and are separate from those of HTTP. Logs escape every value.
- **Must not:** reference `Http.Server` or look at the data after the first message.
