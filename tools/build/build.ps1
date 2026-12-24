<#
.SYNOPSIS
  Builds and tests everything, then publishes the program and tests the published version.
.PARAMETER Quick
  Build and test only; do not publish.
.PARAMETER Linux
  Also run build.sh inside WSL.
#>
[CmdletBinding()]
param([switch]$Quick, [switch]$Linux)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
Set-Location $root

function Invoke-Step([string]$Name, [scriptblock]$Action) {
    Write-Host "== $Name"
    & $Action
    if ($LASTEXITCODE -ne 0) { throw "$Name failed with exit code $LASTEXITCODE" }
}

Invoke-Step 'Restore' { dotnet restore NETWebServer.slnx --locked-mode -v quiet }
Invoke-Step 'Build' { dotnet build NETWebServer.slnx -c Release --no-restore -v quiet --nologo }
Invoke-Step 'Test' { dotnet test --solution NETWebServer.slnx -c Release --no-build }

if (-not $Quick) {
    & "$PSScriptRoot\publish.ps1"
    $env:NWS_TEST_PROGRAM = "$root\artifacts\windows\publish\NETWebServer.Server\release_win-x64\netwebserver.exe"
    try {
        Invoke-Step 'Test the published program' {
            dotnet test --project tests/NETWebServer.Server.Tests -c Release --no-build
        }
    }
    finally { Remove-Item Env:NWS_TEST_PROGRAM }
}

if ($Linux) {
    $script = '/mnt/' + $root.Substring(0, 1).ToLower() + $root.Substring(2).Replace('\', '/') + '/tools/build/build.sh'
    $arguments = @('--', 'bash', $script)
    if ($Quick) { $arguments += '--quick' }
    Invoke-Step 'Linux, through WSL' { wsl.exe @arguments }
}
Write-Host 'All steps passed.'
