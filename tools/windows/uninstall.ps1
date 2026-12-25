<#
.SYNOPSIS
Removes the NETWebServer service and program.

.DESCRIPTION
The data directory with the configuration, keys, logs and web pages is kept, unless -RemoveData is
given. Run it as administrator, or with -WhatIf to see what it does.
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [string]$ProgramDirectory = (Join-Path $env:ProgramFiles 'NETWebServer'),
    [string]$DataDirectory = (Join-Path $env:ProgramData 'NETWebServer'),
    [switch]$RemoveData
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$service = 'NETWebServer'

$identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $WhatIfPreference -and -not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this as administrator, or use -WhatIf to see what it does.'
}

# Only the script for pools can give sites their old permissions back.
$pools = @(Get-Service -Name 'NETWebServerPhp-*' | ForEach-Object { $_.Name.Substring('NETWebServerPhp-'.Length) })
if ($pools.Count -gt 0) {
    throw "Remove the PHP pools first, with tools\windows\Remove-PhpPool.ps1 -Name NAME: $($pools -join ', ')"
}

if (Get-Service -Name $service -ErrorAction SilentlyContinue) {
    if ($PSCmdlet.ShouldProcess($service, 'Stop and delete the service')) {
        Stop-Service -Name $service
        & sc.exe delete $service | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "sc.exe delete failed with code $LASTEXITCODE"
        }
    }
}

Get-NetFirewallRule -Name 'NETWebServer-TCP-*', 'NETWebServer-UDP-*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule -Confirm:$false

# Only what the installer put there, in case the directory was chosen badly.
$program = Join-Path $ProgramDirectory 'netwebserver.exe'
if (Test-Path -LiteralPath $program) {
    Remove-Item -LiteralPath $program
    foreach ($name in 'msquic.dll', 'netwebserver-php-host.exe') {
        Remove-Item -LiteralPath (Join-Path $ProgramDirectory $name) -ErrorAction SilentlyContinue
    }
    if (-not (Get-ChildItem -LiteralPath $ProgramDirectory -Force)) {
        Remove-Item -LiteralPath $ProgramDirectory -Confirm:$false
    }
}

if ($RemoveData) {
    foreach ($name in 'conf', 'logs', 'run', 'temp', 'html') {
        $path = Join-Path $DataDirectory $name
        if (Test-Path -LiteralPath $path) {
            Remove-Item -LiteralPath $path -Recurse
        }
    }
}
else {
    Write-Host "Kept: $DataDirectory. Use -RemoveData to delete it."
}
