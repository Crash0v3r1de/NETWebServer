# Spike 06: Publish settings, GC modes and environment variables

**Question.** Which publish properties should the release build use, and can environment variables still change an AOT executable?

**What was run.** The TLS echo program from [spike 01](01-aot-linux.md), published in 12 variants on Windows 11 (32 logical processors) and WSL2 Ubuntu (8 processors), both x64. Memory was read 2.5 s after start, and again 2 s after 200 TLS connections made one after another. Memory figures are medians of 3 runs, start times medians of 30 launches. The client and server ran on the same machine.

## Result: sizes and memory

"Total" is the working set on Windows and resident memory on Linux. "Private" is private bytes on Windows and `RssAnon` on Linux. Sizes and memory are in MiB (1,048,576 bytes).

**Windows**

| Variant | Exe | Idle total | Idle private | After 200, total | After 200, private | Start |
|---|---|---|---|---|---|---|
| Defaults | 3.77 | 14.4 | 6.6 | 17.8 | 8.8 | 11.8 ms |
| `InvariantGlobalization` (IG) | 3.55 | 12.8 | 6.1 | 16.1 | 8.2 | 17.3 ms |
| IG, `UseSystemResourceKeys` | 3.54 | 12.8 | 6.0 | 16.3 | 8.4 | 21.9 ms |
| IG, `OptimizationPreference=Size` | 3.14 | 13.3 | 6.5 | 16.7 | 8.8 | 12.2 ms |
| IG, `OptimizationPreference=Speed` | 3.72 | 12.8 | 6.1 | 16.2 | 8.2 | 11.6 ms |
| IG, `IlcInstructionSet=x86-64-v3` | 3.56 | 12.8 | 6.1 | 16.1 | 8.2 | 11.7 ms |
| IG, `StackTraceSupport=false` | 3.25 | 12.8 | 6.1 | 16.2 | 8.3 | 11.7 ms |
| IG, server GC | 3.81 | 15.3 | 19.1 | 18.8 | 21.4 | 14.7 ms |
| IG, non-concurrent GC | 3.55 | 12.4 | 5.6 | 15.7 | 7.8 | 11.7 ms |
| IG, `ConserveMemory=5` | 3.55 | 12.8 | 6.1 | 16.3 | 8.2 | 11.8 ms |
| IG, `HeapHardLimit` 200 MB | 3.55 | 12.2 | 5.5 | 15.5 | 7.7 | 11.7 ms |
| IG, server GC, `ConserveMemory=5` | 3.81 | 15.8 | 19.2 | 19.2 | 21.5 | 15.4 ms |

The 17.3 and 21.9 ms start times are probably noise: other work was running on the machine, and the variants built from them start in under 13 ms.

**Linux**

| Variant | Exe | Idle total | Idle private | After 200, total | After 200, private | Start |
|---|---|---|---|---|---|---|
| Defaults | 5.91 | 17.0 | 2.5 | 25.5 | 6.4 | 2.3 ms |
| IG | 5.70 | 12.0 | 2.2 | 16.0 | 5.7 | 1.8 ms |
| IG, `UseSystemResourceKeys` | 5.72 | 11.9 | 2.2 | 15.8 | 5.6 | 1.4 ms |
| IG, `OptimizationPreference=Size` | 5.51 | 11.9 | 2.2 | 15.8 | 5.7 | 1.4 ms |
| IG, `OptimizationPreference=Speed` | 5.99 | 12.2 | 2.2 | 16.0 | 5.6 | 1.5 ms |
| IG, `IlcInstructionSet=x86-64-v3` | 5.72 | 12.0 | 2.2 | 15.8 | 5.6 | 1.5 ms |
| IG, `StackTraceSupport=false` | 5.22 | 12.2 | 2.2 | 16.0 | 5.6 | 1.5 ms |
| IG, server GC | 5.99 | 12.9 | 2.9 | 16.7 | 6.2 | 2.3 ms |
| IG, non-concurrent GC | 5.70 | 12.0 | 2.2 | 15.9 | 5.6 | 1.5 ms |
| IG, `ConserveMemory=5` | 5.70 | 11.9 | 2.2 | 15.8 | 5.6 | 1.5 ms |
| IG, `HeapHardLimit` 200 MB | 5.70 | 11.9 | 2.2 | 15.8 | 5.5 | 1.5 ms |
| IG, server GC, `ConserveMemory=5` | 5.99 | 12.9 | 2.9 | 16.6 | 6.2 | 2.3 ms |

What matters:

- **`InvariantGlobalization` is the only setting with a clear memory gain.** On Linux it saves 5 MB idle and 9.5 MB after load, because ICU is not loaded.
- **`UseSystemResourceKeys` saves almost nothing** (0.01 MB on Windows, slightly larger on Linux) and replaces messages with keys: "An invalid IP address was specified." became `dns_bad_ip_address`.
- **Server GC** adds 13 MB of private memory at idle on 32 processors, and 0.7 MB on 8. The program barely used the heap, so this says nothing about behaviour under load.
- `ConserveMemory` made no difference at idle.

## Result: how settings reach an AOT executable

- `RuntimeHostConfigurationOption` items in the project are built into the executable and work, for example `System.GC.HeapHardLimit` and `System.GC.ConserveMemory`.
- `runtimeconfig.template.json` is **ignored** with a build warning, which our warnings-as-errors setting may turn into an error.
- **A heap limit can be set while running**, on both systems. With the limit set to 200 MB, allocation stopped with `OutOfMemoryException` after 197 MB:

```csharp
AppContext.SetData("GCHeapHardLimit", 200UL << 20);   // must be ulong
GC.RefreshMemoryLimit();
```

## Result: environment variables still influence an AOT executable

| Variable | Effect on the AOT program |
|---|---|
| `DOTNET_gcServer=1`, workstation build | **None.** The GC flavour is fixed at build time |
| `DOTNET_gcServer=0`, server build (Linux) | **Switches to workstation GC** |
| `DOTNET_GCHeapCount=2`, server build (Linux) | Changes the number of heaps |
| `DOTNET_gcConcurrent=0` | Turns off concurrent GC |
| `DOTNET_GCHeapHardLimit` | Applies, and **overrides the value built into the executable** (override tested on Linux). An impossibly small value stops the program at start with no message |
| `DOTNET_GCConserveMemory`, `DOTNET_GCgen0size`, `DOTNET_GCGen0MaxBudget` | Apply |
| `DOTNET_PROCESSOR_COUNT=2` | Applies |
| `DOTNET_ThreadPool_ForceMinWorkerThreads` | Applies on Linux, not on Windows |
| `COMPlus_GCHeapHardLimit` (old prefix) | None |
| `OPENSSL_CONF` (Linux) | **Changes TLS.** A file with `MaxProtocol=TLSv1.2` lowered the connection from TLS 1.3 to 1.2 |

Unless marked otherwise, results were the same on Windows and Linux.

## Recommended publish properties

```xml
<PublishAot>true</PublishAot>
<InvariantGlobalization>true</InvariantGlobalization>
<OptimizationPreference>Speed</OptimizationPreference>     <!-- 0.2 to 0.3 MB larger; confirm the gain in M1 -->
<ServerGarbageCollection>false</ServerGarbageCollection>   <!-- compare with server GC in M1 -->
<ConcurrentGarbageCollection>true</ConcurrentGarbageCollection>
<UseSystemResourceKeys>false</UseSystemResourceKeys>       <!-- keep readable errors -->
<StackTraceSupport>true</StackTraceSupport>                <!-- 0.3 to 0.5 MB, needed for crash reports -->
<!-- IlcInstructionSet: leave unset, so older processors keep working -->
```

## Consequences

- "No environment configuration" holds for NETWebServer's own settings, but **the runtime and OpenSSL still read the environment, and that cannot be switched off with the settings tested here**. The documentation should say so.
- Startup should log a warning for every `DOTNET_*` variable, and on Linux for `OPENSSL_CONF`. By then the GC has already read them, so a warning is the realistic response. Under systemd, a unit starts with a clean environment unless the administrator adds to it, and `UnsetEnvironment=` can remove known names.
- Set allowed TLS versions explicitly from the configuration instead of relying on the defaults. Whether that fully overrides `OPENSSL_CONF` must be tested in M2.
- `memory_budget` can set the GC limit from the configuration file at startup, with no environment variable. It covers only the managed heap, not TLS or other native memory. Reaching it causes `OutOfMemoryException`, so the server's own limits must act earlier.
- The GC flavour is chosen at build time. If M1 shows that both are useful, that means two builds, or a server build switched by an environment variable, which the configuration rule excludes.

## Not tested

- Throughput or latency of any variant. All speed-related choices wait for M1.
- Memory with many simultaneous connections, and server GC under load.
- Processors without AVX2 (needed for the `x86-64-v3` build), and arm64.
- Other variables read by the base library or OpenSSL, such as proxy and certificate path variables.
