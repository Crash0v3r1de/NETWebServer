# NETWebServer.Configuration

Reads and writes nginx-style configuration files. Every NETWebServer program uses this project for all of its configuration.

- **Input trusted:** configuration files are written by administrators, but the text is still treated as untrusted: it may be malformed, very deep or very large.
- **Limits enforced:** file size, value length, nesting depth, include depth and file count.
- **Unknown directives are errors.** Nothing is skipped silently.
- **Writing** changes only the text that was asked for, escapes every value, and replaces files atomically with a backup.
- **Must not:** know about HTTP or any other feature. Features supply their own `DirectiveSpec` tables.
