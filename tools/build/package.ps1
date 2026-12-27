<#
.SYNOPSIS
Makes a zip archive with the published programs and the scripts that install them.

.DESCRIPTION
Run tools\build\publish.ps1 first. The archive goes to artifacts\packages. To install it, unpack it
and run install.ps1 as administrator.
#>
[CmdletBinding()]
param([string]$Runtime = 'win-x64')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$version = ([xml](Get-Content -Raw -LiteralPath "$root\Directory.Build.props")).SelectSingleNode('//Version').InnerText
$out = Join-Path $root 'artifacts\packages'
$name = "netwebserver-$version-$Runtime"
$stage = Join-Path $out $name

if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse }
New-Item -ItemType Directory -Force -Path "$stage\bin", "$stage\docs\dotnet" | Out-Null

$publish = "$root\artifacts\windows\publish"
foreach ($file in "NETWebServer.Server\release_$Runtime\netwebserver.exe", "NETWebServer.Server\release_$Runtime\msquic.dll",
    "NETWebServer.PhpHost\release_$Runtime\netwebserver-php-host.exe") {
    if (-not (Test-Path -LiteralPath "$publish\$file")) { throw "There is no $publish\$file. Run tools\build\publish.ps1 first." }
    Copy-Item -LiteralPath "$publish\$file" -Destination "$stage\bin"
}
Copy-Item -Path "$root\tools\windows\*" -Destination $stage
Copy-Item -LiteralPath "$root\LICENSE", "$root\NOTICE", "$root\THIRD-PARTY-NOTICES.txt" -Destination $stage
Copy-Item -Path "$root\docs\*.md" -Destination "$stage\docs"

# The .NET runtime is part of the programs, and its licence asks for these.
# The licence next to dotnet.exe is the one of the installer, so they come from the package that was built in.
$packages = ((dotnet nuget locals global-packages --list) -replace '^global-packages: ', '').Trim()
$quic = (Get-FileHash -LiteralPath "$stage\bin\msquic.dll").Hash
$pack = Get-ChildItem -Directory "$packages\microsoft.netcore.app.runtime.nativeaot.$Runtime" |
    Where-Object { (Get-FileHash -LiteralPath "$($_.FullName)\runtimes\$Runtime\native\msquic.dll").Hash -eq $quic } | Select-Object -First 1
if (-not $pack) { throw 'The package of the .NET runtime that was built in was not found.' }
Copy-Item -LiteralPath "$($pack.FullName)\LICENSE.TXT", "$($pack.FullName)\THIRD-PARTY-NOTICES.TXT" -Destination "$stage\docs\dotnet"

$archive = "$stage.zip"
if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive }
Compress-Archive -LiteralPath $stage -DestinationPath $archive
Remove-Item -LiteralPath $stage -Recurse
Write-Host $archive
Write-Host "SHA-256 $((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash)"
