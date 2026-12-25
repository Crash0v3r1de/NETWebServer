<#
.SYNOPSIS
Removes a PHP pool that New-PhpPool.ps1 made.

.DESCRIPTION
Deletes the service, and with it the account, and gives the site its old permissions back. The
site is never deleted. The log, sessions and settings of the pool are kept unless -RemoveData is
given. Run it as administrator, or with -WhatIf to see what it does.
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [Parameter(Mandatory)][string]$Name,
    [string]$DataDirectory = (Join-Path $env:ProgramData 'NETWebServer'),
    [switch]$RemoveData
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PhpPool.Common.ps1')

if ($Name -cnotmatch '^[a-z][a-z0-9-]{0,14}$') { throw "Invalid name `"$Name`"." }
Assert-Administrator $WhatIfPreference
$service = "NETWebServerPhp-$Name"
$poolData = Join-Path $DataDirectory "php\$Name"
$conf = Join-Path $DataDirectory "conf\php\$Name.conf"
$saved = Join-Path $poolData 'site-permissions.txt'

$exists = [bool](Get-Service -Name $service -ErrorAction SilentlyContinue)
if ($exists -and $PSCmdlet.ShouldProcess($service, 'Stop the service')) { Stop-Service -Name $service }

# Before the service is deleted, because its account loses its name then.
if (Test-Path -LiteralPath $saved) {
    $site, $sddl = [IO.File]::ReadAllLines($saved)
    if ((Test-Path -LiteralPath $site) -and $PSCmdlet.ShouldProcess($site, 'Restore the permissions of the site')) {
        Restore-Permissions $site $sddl
        Remove-Item -LiteralPath $saved -Confirm:$false
        # Folders that were writable have a rule of their own.
        Get-ChildItem -LiteralPath $site -Directory -Recurse -Attributes !ReparsePoint | ForEach-Object {
            $rules = (Get-Acl -LiteralPath $_.FullName).Access | Where-Object { -not $_.IsInherited -and "$($_.IdentityReference)" -like "*$service" }
            if ($rules) {
                $acl = Get-Acl -LiteralPath $_.FullName
                $rules | ForEach-Object { [void]$acl.RemoveAccessRule($_) }
                Set-Acl -LiteralPath $_.FullName -AclObject $acl
            }
        }
    }
}

if (-not $exists) {
    Write-Host "There is no service $service."
}
elseif ($PSCmdlet.ShouldProcess($service, 'Delete the service')) {
    $account = (Get-CimInstance Win32_Service -Filter "Name='$service'").StartName
    & sc.exe delete $service | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "sc.exe delete failed with code $LASTEXITCODE" }
    Write-Host "Deleted $service, which ran as $account."
}

if (Test-Path -LiteralPath $conf) {
    if ($RemoveData) { Remove-Item -LiteralPath $conf }
    else {
        # Under this name "include php/*.conf" does not find it.
        Move-Item -LiteralPath $conf -Destination "$conf.removed" -Force
        Write-Host "Kept: $conf.removed and $poolData. Use -RemoveData to delete them."
    }
}
if ($RemoveData -and (Test-Path -LiteralPath $poolData)) { Remove-Item -LiteralPath $poolData -Recurse }
