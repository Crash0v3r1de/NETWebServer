<#
.SYNOPSIS
  Publishes the program as a native executable for this system and reports its size.
#>
[CmdletBinding()]
param([string]$Runtime = 'win-x64')

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..\..").Path

# The native linker is found with vswhere, which is often not on PATH.
$installer = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
if ((Test-Path "$installer\vswhere.exe") -and ($env:PATH -notlike "*$installer*")) {
    $env:PATH = "$env:PATH;$installer"
}

$commit = git -C $root rev-parse --short=12 HEAD
if (git -C $root status --porcelain) { $commit += '-modified' }

Write-Host '== Publish netwebserver'
dotnet publish "$root\src\Hosts\NETWebServer.Server" -c Release -r $Runtime -v quiet --nologo "-p:SourceRevisionId=$commit"
if ($LASTEXITCODE -ne 0) { throw "publish failed with exit code $LASTEXITCODE" }

$folder = "$root\artifacts\windows\publish\NETWebServer.Server\release_$Runtime"
Get-ChildItem $folder -File | Where-Object Extension -ne '.pdb' | ForEach-Object { '{0,12:N0}  {1}' -f $_.Length, $_.Name }
