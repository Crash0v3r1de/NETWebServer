# NETWebServer.Http.StaticFiles

Serves files: `root`, `alias`, `index`, `try_files`, `types`, `charset`, `autoindex`, `open_file_cache`, `gzip_static` and `brotli_static`.

- **Input trusted:** the configuration. The path is client data, already decoded and normalised once by `NETWebServer.Http`.
- **What is checked is the opened file, not its name** (`FileLocator`). On Linux the kernel refuses links while it opens the file (`openat2`), so the file is where its path says. If there is a link, or on Windows, the real path of the open file is read back and must be the expected one. Where the root itself is, is remembered for one second, and only a file exactly below that place passes without a new look. A symbolic link may lead elsewhere only within the root.
- **On Windows every name must be exact.** Another case, short names (`PROGRA~1`), a dot or space at the end, `:`, `\` and device names all give 404, so no second name can get around a rule in a location.
- **Differences from nginx:** links that leave the root are refused unless `disable_symlinks off;`. Names that start with a dot give 404 unless `serve_dotfiles on;`, except `/.well-known`. A redirect to a directory is relative, so it never repeats the client's `Host`.
- **Not supported yet:** several ranges in one request get the whole file, which the standard allows.
- **Must not:** write or delete files.

## Speed

- **Linux:** files of more than 4 KB go from the kernel to the socket without a copy (`sendfile`), unless the connection is encrypted or the content is compressed. No setting is needed.
- **Windows:** files up to 1 MB are read at once, and larger ones asynchronously.

Results next to nginx are in [static-files.md](../../../docs/benchmarks/static-files.md).

## Many small files on Windows

Opening a file costs far more on Windows than on Linux, and several processors that open files at the same time wait for each other. On a Windows Server 2019 test machine with 8 processors, a 1 KB file reached about 5,700 requests per second before opening became cheaper, and 71,000 with `open_file_cache max=1000;`. Use it on Windows wherever many small files are served. A changed file is then seen after up to 60 seconds (`open_file_cache_valid`).
