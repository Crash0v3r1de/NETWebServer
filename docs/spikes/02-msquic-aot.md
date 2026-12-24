# Spike 02: MsQuic beside an AOT build

**Question.** Can `msquic.dll` be placed in the AOT publish output without a package, and does QUIC then work? How does Linux behave without `libmsquic`?

**What was run.** A program that checks `QuicListener.IsSupported`, then sends 1,000,000 random bytes through a QUIC echo on loopback and compares them. It was published with AOT on Windows 11 (SDK 10.0.405, runtime 10.0.16) with and without the target below, and on WSL2 Ubuntu, where `libmsquic` is not installed.

## Result: works on Windows with a small MSBuild target

| Build | `IsSupported` | Outcome |
|---|---|---|
| Windows AOT, plain | `False` | `PlatformNotSupportedException` from `ListenAsync` |
| Windows AOT, with the target | `True` | 1,000,000 bytes echoed and equal, TLS 1.3. The library was loaded from the publish folder, file version 2.5.12 |
| Windows AOT, plain, `msquic.dll` only in the current directory | `False` | The current directory is not searched |
| Linux AOT, no `libmsquic` | `False` | Same exception. The process continues normally |

`msquic.dll` adds 0.5 MB. On Linux, the program looks for `libmsquic.so.2`, first beside the executable and then in the system library folders.

## Code to reuse

```xml
<Target Name="NwsAddMsQuic" BeforeTargets="ComputeResolvedFilesToPublishList"
        Condition="'$(PublishAot)' == 'true' and $(RuntimeIdentifier.StartsWith('win-'))">
  <PropertyGroup>
    <NwsMsQuicDir Condition="'$(NwsMsQuicDir)' == ''">$(NetCoreTargetingPackRoot)\..\shared\Microsoft.NETCore.App\$(BundledNETCoreAppPackageVersion)</NwsMsQuicDir>
    <_NwsMsQuic>$([System.IO.Path]::GetFullPath('$(NwsMsQuicDir)\msquic.dll'))</_NwsMsQuic>
  </PropertyGroup>
  <Error Condition="'$(RuntimeIdentifier)' != '$(NETCoreSdkRuntimeIdentifier)'"
         Text="The installed runtime is $(NETCoreSdkRuntimeIdentifier); msquic.dll for $(RuntimeIdentifier) must be supplied with NwsMsQuicDir." />
  <Error Condition="!Exists('$(_NwsMsQuic)')" Text="msquic.dll not found: $(_NwsMsQuic)" />
  <ItemGroup>
    <ResolvedFileToPublish Include="$(_NwsMsQuic)" RelativePath="msquic.dll" CopyToPublishDirectory="PreserveNewest" />
  </ItemGroup>
</Target>
```

The first `Error` also fires when `NwsMsQuicDir` is supplied for another architecture. Add `and '$(NwsMsQuicDir)' == ''`, evaluated before the default is set, if cross-building is needed.

## Consequences

- No `PackageReference` is needed. The file comes from the shared runtime that matches the SDK's bundled version. The build machine must have that runtime installed, and the build fails clearly if it does not.
- The copied `msquic.dll` is not serviced by .NET updates. Each .NET security update that touches MsQuic needs a new build.
- Check `QuicListener.IsSupported` once at startup. If a server requires HTTP/3 and it is `False`, stop with a message; otherwise log that HTTP/3 is unavailable.
- On Linux, `libmsquic` stays an optional system package.

## Not tested

- Windows Server 2019 and Windows 10. A failure there would come from missing TLS 1.3, not from packaging.
- QUIC on Linux with `libmsquic` installed, and Windows arm64.
- QUIC between two machines, or with a client other than .NET.
