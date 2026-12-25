# NETWebServer.Cache

Keeps responses in files and small ones in memory too: which may be kept, for how long, where they are, and which are deleted. It knows nothing about connections, locations or the configuration format. The proxy decides when to ask it (`NETWebServer.Proxy/Caching`). How to use it is in `docs/caching.md`.

- **Input trusted:** none. Headers come from other servers, and a file in the cache folder can be damaged or changed.
- **Who may share a response** is decided in one place (`Freshness.cs`). What it does not know, it does not keep.
- **A file is written under another name and renamed when it is complete.** A crash leaves only unfinished files, which the next start deletes.
- **Files are checked when they are read:** the head and the length every time, and the body by a checksum. Bodies that are too large for the memory are checked once after each start, before the first byte is sent. A damaged file counts as a miss and is deleted. The checksums are no protection against somebody who can write to the folder.
- **The full key is compared,** not only its hash.
- **One request fetches, others wait** (`CacheFill`): they can read the response while it still arrives.
- **Limits enforced:** entries (`keys_zone`), bytes on disk, free space on the disk, and bytes in memory, which count toward the memory budget of the server.
- **Files:** names are hashes, so no text from a client becomes part of a path. The folder is made for the account of the server only.
- **Must not:** make requests, or keep a response because of anything other than its own headers and the given rules.
