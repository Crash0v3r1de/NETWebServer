# Spike 01: Native AOT on Linux

**Question.** Does a Native AOT build with sockets and TLS build and run on Linux, what does it need at run time, and does it work with `MemoryDenyWriteExecute=yes`?

**Environment.** WSL2 Ubuntu, x64, glibc, systemd 255, SDK 10.0.115, clang. No NuGet package other than the AOT compiler.

**What was run.** A small program with a TCP listener and an `SslStream` echo, using a certificate made in memory. It was published with `dotnet publish -r linux-x64 -c Release -p:PublishAot=true`. It was started directly, traced with `strace`, and run through `systemd-run --user`.

## Result: works

| Check | Result |
|---|---|
| Publish | No errors or warnings |
| Executable, default settings | 6.2 MB (6,195,824 bytes), symbols in a separate 9.9 MB `.dbg` file |
| TLS echo | TLS 1.3, `TLS_AES_256_GCM_SHA384` |
| Start: launch, bind a listener, print, exit (50 runs) | Median 2.2 ms, range 2.1 to 3.2 ms |
| Idle after 3 s, one listener and a loaded certificate | 17.4 MB resident, of which 2.6 MB is private (`RssAnon`) |
| After 200 TLS connections, one after another | 26.2 MB resident, 6.7 MB private |

**Libraries**

- `ldd` shows only `libm`, `libc` and the loader.
- Loaded while running: `libssl.so.3`, `libcrypto.so.3`, `libgcc_s.so.1`, `libstdc++.so.6`, and ICU (`libicuuc`, `libicui18n`, `libicudata`).
- `ldd` does not show OpenSSL, so packages must declare it as a dependency. ICU is not needed with `InvariantGlobalization`; see [spike 06](06-publish-settings.md).

**systemd hardening**, in a user unit:

| Run | Result |
|---|---|
| Control: Python asks for a writable and executable mapping, setting off | Allowed |
| Same control, `MemoryDenyWriteExecute=yes` | Refused, so the setting is enforced |
| AOT program with TLS, `MemoryDenyWriteExecute=yes` | Works |
| Same program as a normal JIT build, `MemoryDenyWriteExecute=yes` | Fails, exit code 1 |
| Same JIT build, setting off | Works |
| AOT with `MemoryDenyWriteExecute`, `NoNewPrivileges`, `SystemCallFilter=@system-service`, `SystemCallArchitectures=native`, `LockPersonality`, and `RestrictAddressFamilies=AF_INET AF_INET6 AF_UNIX` | Works, including TLS |

## Consequences

- Decision D3 (AOT release builds) holds on Linux, and the hardening planned in section 7.6 is possible.
- A JIT build cannot use the same unit file. If the M1 comparison ships a JIT build for testing, it needs its own unit.
- Packages must depend on OpenSSL 3. Without it, TLS fails at run time, not at start, so startup should check it whenever TLS is configured.
- The memory target of 40 MB idle leaves room, but the shared library pages count as resident.

## Not tested

- arm64, Alpine (musl), Debian, a physical Linux machine, or a system unit run by the system manager.
- `ProtectSystem=strict`, `PrivateTmp`, and a system call filter narrower than `@system-service`.
- A machine without OpenSSL.
- Compatibility of the executable with an older glibc than the build machine's.
