<#
.SYNOPSIS
  Publishes the programs as native executables for this system and reports their size.
.PARAMETER Runtime
  win-x64 or win-x86.
.PARAMETER Version
  The default is the version in Directory.Build.props.
#>
[CmdletBinding()]
param([ValidateSet('win-x64', 'win-x86')][string]$Runtime = 'win-x64', [string]$Version)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..\..").Path

# The native linker is found with vswhere, which is often not on PATH.
$installer = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
if ((Test-Path "$installer\vswhere.exe") -and ($env:PATH -notlike "*$installer*")) {
    $env:PATH = "$env:PATH;$installer"
}

$commit = git -C $root rev-parse --short=12 HEAD
if (git -C $root status --porcelain) { $commit += '-modified' }

$properties = @("-p:SourceRevisionId=$commit")
if ($Version) { $properties += "-p:Version=$Version" }
foreach ($project in 'NETWebServer.Server', 'NETWebServer.PhpHost') {
    Write-Host "== Publish $project"
    dotnet publish "$root\src\Hosts\$project" -c Release -r $Runtime -v quiet --nologo @properties
    if ($LASTEXITCODE -ne 0) { throw "publish failed with exit code $LASTEXITCODE" }

    $folder = "$root\artifacts\windows\publish\$project\release_$Runtime"
    Get-ChildItem $folder -File | Where-Object Extension -ne '.pdb' | ForEach-Object { '{0,12:N0}  {1}' -f $_.Length, $_.Name }
}
