<#
.SYNOPSIS
  Runs the fuzzer for one target, or for all of them side by side.
#>
[CmdletBinding()]
param(
    [ValidateSet('all', 'http1-head', 'http1-chunked', 'http1-response', 'cgi-response', 'fastcgi', 'memcached', 'dns', 'preface', 'client-hello', 'cache-file', 'cache-headers', 'config', 'hpack', 'http3', 'jwt')][string]$Target = 'all',
    [double]$Minutes = 10,
    [int]$Seed = (Get-Random)
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$project = "$root\tests\NETWebServer.Fuzz"
$program = "$root\artifacts\windows\fuzz\program-$PID"

dotnet publish $project -c Release -o $program -v quiet --nologo
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

# A second copy does the work, because an assembly cannot be changed while it is loaded.
$tool = "$program-tool"
Copy-Item $program $tool -Recurse
try {
    dotnet "$tool\NETWebServer.Fuzz.dll" --instrument $program
    if ($LASTEXITCODE -ne 0) { throw 'instrumenting failed' }

    $targets = if ($Target -eq 'all') { 'http1-head', 'http1-chunked', 'http1-response', 'cgi-response', 'fastcgi', 'memcached', 'dns', 'preface', 'client-hello', 'cache-file', 'cache-headers', 'config', 'hpack', 'http3', 'jwt' } else { , $Target }
    $runs = foreach ($name in $targets) {
        $output = "$root\artifacts\windows\fuzz\$name"
        New-Item -ItemType Directory -Force $output | Out-Null
        $minutesText = $Minutes.ToString([Globalization.CultureInfo]::InvariantCulture)
        $arguments = "`"$program\NETWebServer.Fuzz.dll`" $name $minutesText `"$project\corpus\$name`" `"$output`" $Seed"
        $process = Start-Process dotnet $arguments -PassThru -NoNewWindow
        $null = $process.Handle  # keeps the exit code available
        $process
    }
    $runs | Wait-Process
    $failed = @($runs | Where-Object ExitCode -ne 0).Count
    if ($failed) { throw "$failed target(s) failed, seed $Seed" }
}
finally { Remove-Item $program, $tool -Recurse -Force -ErrorAction SilentlyContinue }
