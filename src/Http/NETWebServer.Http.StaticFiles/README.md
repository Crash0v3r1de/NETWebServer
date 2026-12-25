# NETWebServer.Http.StaticFiles

Serves files: `root`, `alias`, `index`, `try_files`, `types`, `charset`, `autoindex`, `open_file_cache`, `gzip_static` and `brotli_static`.

- **Input trusted:** the configuration. The path is client data, already decoded and normalised once by `NETWebServer.Http`.
- **What is checked is the opened file, not its name** (`FileLocator`). After opening, the real path of the file is read back and must be the expected one. A symbolic link may lead elsewhere only within the root.
- **On Windows every name must be exact.** Another case, short names (`PROGRA~1`), a dot or space at the end, `:`, `\` and device names all give 404, so no second name can get around a rule in a location.
- **Differences from nginx:** links that leave the root are refused unless `disable_symlinks off;`. Names that start with a dot give 404 unless `serve_dotfiles on;`, except `/.well-known`. A redirect to a directory is relative, so it never repeats the client's `Host`.
- **Not supported yet:** several ranges in one request get the whole file, which the standard allows.
- **Must not:** write or delete files.

## Speed on Windows

Opening a file costs far more on Windows than on Linux, and several processors that open files at the same time wait for each other. On a Windows Server 2019 test machine with 8 processors, a 1 KB file reached about 5,700 requests per second, and 71,000 with `open_file_cache max=1000;`. Use it on Windows wherever many small files are served. A changed file is then seen after up to 60 seconds (`open_file_cache_valid`).
