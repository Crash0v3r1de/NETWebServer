# NETWebServer.Store

Counters in memory of a fixed size, used by request limits, connection limits and quotas.

- **Input trusted:** nothing. Keys may be chosen by an attacker, so they are hashed with SHA-256 and a random salt. Nobody can aim at one bucket or one counter, and the values themselves are not kept.
- **Limits enforced:** a zone gets all its memory when it is created and never grows. It is charged to the memory budget.
- **When a zone is full:** a request rate or a quota forgets the client that was idle longest. A count of open requests is never forgotten, so new clients are refused instead.
- **Zones survive a reload** while their name, size and key stay the same.
- **Must not:** be reachable from the network. Other programs get their own store with its own memory.
