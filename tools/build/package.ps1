<#
.SYNOPSIS
Makes a zip archive with the published programs and the scripts that install them.

.DESCRIPTION
Run tools\build\publish.ps1 with the same -Runtime and -Version first. The archive goes to
artifacts\packages. To install it, unpack it and run install.ps1 as administrator.

.PARAMETER Runtime
win-x64 or win-x86.

.PARAMETER Version
The default is the version in Directory.Build.props.

.PARAMETER Installer
Also make an installer with NSIS, from tools\build\installer.nsi.
#>
[CmdletBinding()]
param([ValidateSet('win-x64', 'win-x86')][string]$Runtime = 'win-x64', [string]$Version, [switch]$Installer)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
if (-not $Version) { $Version = ([xml](Get-Content -Raw -LiteralPath "$root\Directory.Build.props")).SelectSingleNode('//Version').InnerText }
$out = Join-Path $root 'artifacts\packages'
$name = "netwebserver-$Version-$Runtime"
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
$made = @($archive)

if ($Installer) {
    $makensis = @((Get-Command makensis.exe -ErrorAction SilentlyContinue | ForEach-Object Source), "${env:ProgramFiles(x86)}\NSIS\makensis.exe") |
        Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
    if (-not $makensis) { throw 'NSIS was not found. It is at https://nsis.sourceforge.io' }
    $setup = "$stage-setup.exe"
    & $makensis /V2 /WX "/DSTAGE=$stage" "/DOUTFILE=$setup" "/DVERSION=$Version" "/DNUMBER=$(($Version -split '[-+]')[0]).0" "/DARCH=$($Runtime -replace '^win-')" "$PSScriptRoot\installer.nsi"
    if ($LASTEXITCODE -ne 0) { throw "makensis failed with exit code $LASTEXITCODE" }
    $made += $setup
}
Remove-Item -LiteralPath $stage -Recurse
foreach ($file in $made) {
    Write-Host $file
    Write-Host "SHA-256 $((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash)"
}
