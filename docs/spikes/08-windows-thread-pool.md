# Spike 08: The Windows thread pool is not safe for this server

**Question.** Why did a native build on Windows, very rarely, fail many unrelated requests at the same moment, and once stop completely?

**Answer.** A defect in .NET 10. Native (AOT) programs on Windows use the *Windows thread pool* by default. For every asynchronous operation it takes a record from a list of free records, and under load the list can hand out the same record twice. All our programs now use the *.NET thread pool*, which does not have this list:

```xml
<UseWindowsThreadPool>false</UseWindowsThreadPool>
```

It is set in `Directory.Build.props`. The build stops with error `NWS005` if a native program uses the other pool. Linux and non-native builds were never affected.

## What was seen

- **Failed requests.** In the test with 1,000 reloads, once in many runs, file reads, new connections and a reload failed together with `ArgumentException: 'preAllocated' is already in use`. The objects had nothing to do with each other.
- **A stopped server.** With 2,000 clients that open and close connections as fast as possible, the server ended once in three runs of 8 seconds:

```
System.NullReferenceException
   at System.Net.Sockets.SocketAsyncEventArgs.<>c.<.cctor>b__178_0(UInt32, UInt32, NativeOverlapped*)
   at System.Threading.ThreadPoolBoundHandle.OnNativeIOCompleted(...)
```

## The cause

`Win32ThreadPoolNativeOverlapped.AllocateNew` in the .NET source takes the first record of a linked list without a lock:

1. Thread A reads the first record, X, and the one after it, Y.
2. Before A goes on, other threads take X, take Y, and put X back.
3. A sees that X is still first, takes it, and makes Y the first free record. But Y is in use.

The next operation gets Y as well. Two operations then share one record: one of them is refused, or the end of one is reported to the other, or the record is cleared while the system still uses it.

**This is a security matter.** Clients who only open and close connections could stop the server. We saw no data reach the wrong client, but shared records are no basis to rule it out.

## Proof without our code

A small native program, with sockets that each belong to one thread and are never used twice at once, on 32 logical processors. Each run lasted 40 seconds and made about 6.3 million operations:

| Thread pool | Failures in run 1 | Run 2 | Run 3 |
|---|---|---|---|
| Windows (the default) | 0 | 0 | **27** |
| .NET | 0 | 0 | 0 |

Three clean runs alone would prove little for such a rare fault. What counts is that the .NET thread pool does not contain the faulty list.

## What the change costs

`netwebserver` sending static files on Windows 11, 32 logical processors, load from the same machine. Medians of 3 runs of 8 seconds:

| | Windows pool | .NET pool |
|---|---|---|
| Private memory, idle | 8.5 MB | 6.8 MB |
| Private memory, after load | 59 MB (2 runs) | 43 MB |
| Threads, after load | 140 to 193 | 59 to 62 |
| 1 KB, 128 connections | 10,919 requests/s | 10,465 requests/s |
| 1 KB, processor time per request | 508 µs | 457 µs |
| 100 KB, 64 connections | 9,794 requests/s | 9,373 requests/s |
| 100 KB, 99 % of answers within | 7.8 ms | 9.8 ms |
| 1 KB with TLS, 128 connections | 14,423 requests/s | 13,754 requests/s |
| 1 KB with TLS, 99 % of answers within | 16.7 ms | 22.8 ms |

About 4 to 5 % fewer requests per second and slower worst answers, for less memory and mostly less processor time. The load program used the same processors, so the figures only compare the two pools.

## The flood of connections, before and after

2,000 clients that open and close connections as fast as they can, against `netwebserver` on Windows Server 2019. Client and server ran on the same machine. The two programs took turns.

| | Windows pool | .NET pool |
|---|---|---|
| 8 processors, 2 machines, 8 runs of 30 seconds on each: **server crashed** | **1 of 16** | **0 of 16** |
| Successful answers | about 5,800 per second | about 5,600 per second |
| Private memory, highest | 44 MB | 23 MB |
| Handles, highest | 2,093 | 907 |
| 2 processors, 8 runs of 20 seconds: server crashed | 0 of 8 | 0 of 8 |

The crash on 8 processors ended the whole server, as it did when the fault was found. The small program without our code did not fail there in six runs of 40 seconds, so the fault is rare on 8 processors. Sixteen clean runs do not prove much alone. Together with the cause above they confirm the change.

## Not tested

- The flood with the new setting on more than 8 processors.
- arm64.

## When to look again

If a later .NET version repairs the list, compare the two pools again before changing the setting.
