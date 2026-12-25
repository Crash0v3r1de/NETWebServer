<#
.SYNOPSIS
Checks the permissions of the web server and its PHP pools. Changes nothing.

.DESCRIPTION
Shows one line for each check. It ends with code 1 if something is open that should not be: for
example a key that a pool can read, a program that ordinary users can change, or a site that
another pool can read. Run it as administrator, and again after changing permissions by hand.

.PARAMETER Name
Check only this pool. The default is every pool on this computer.

.EXAMPLE
tools\windows\Test-NETWebServerPermissions.ps1
#>
[CmdletBinding()]
param(
    [string]$Name = '*',
    [string]$ProgramDirectory = (Join-Path $env:ProgramFiles 'NETWebServer'),
    [string]$DataDirectory = (Join-Path $env:ProgramData 'NETWebServer')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PhpPool.Common.ps1')
Assert-Administrator $false

$failures = 0
$readRights = 0x1 -bor 0x10000000 -bor 0x80000000L
$writeRights = 0x2 -bor 0x4 -bor 0x40 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000 -bor 0x40000000
# Everyone, users, authenticated users, "service", "all services". Every pool belongs to them.
$groups = 'S-1-1-0', 'S-1-5-32-545', 'S-1-5-11', 'S-1-5-6', 'S-1-5-80-0'

function Show-Check([string]$What, [bool]$Ok, [string]$Detail = '') {
    if (-not $Ok) { $script:failures++ }
    Write-Output ('{0,-6} {1}{2}' -f $(if ($Ok) { 'ok' } else { 'FAILED' }), $What, $(if ($Detail -and -not $Ok) { ": $Detail" }))
}
function Get-Sid([string]$Account) {
    if ($Account -in 'LocalSystem', '.\LocalSystem') { return 'S-1-5-18' }
    (New-Object Security.Principal.NTAccount ($Account -replace '^\.\\', "$env:COMPUTERNAME\")).Translate([Security.Principal.SecurityIdentifier]).Value
}
# Whether a rule allows this to one of the accounts. "Deny" rules are left out, which is the safe side.
function Test-Access([string]$Path, [string[]]$Sids, [long]$Rights) {
    foreach ($rule in (Get-Acl -LiteralPath $Path).GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and -not ($rule.PropagationFlags -band 2) -and
            ([long]$rule.FileSystemRights -band $Rights) -and $rule.IdentityReference.Value -in $Sids) { return $true }
    }
    $false
}
function Find-Access([string]$Folder, [string[]]$Sids, [long]$Rights, [string]$Except) {
    if (-not (Test-Path -LiteralPath $Folder)) { return }
    foreach ($item in @(Get-Item -LiteralPath $Folder -Force) + @(Get-ChildItem -LiteralPath $Folder -Recurse -Force)) {
        if ($Except -and "$($item.FullName)\".StartsWith("$Except\", [StringComparison]::OrdinalIgnoreCase)) { continue }
        if (Test-Access $item.FullName $Sids $Rights) { $item.FullName }
    }
}
function Test-Writers([string]$Path) {
    $writers = @(Get-UnsafeWriter $Path | Select-Object -Unique)
    Show-Check "only administrators can change $Path" ($writers.Count -eq 0) ($writers -join ', ')
}

$server = Get-CimInstance Win32_Service -Filter "Name='NETWebServer'"
if (-not $server) { throw 'The web server is not installed.' }
$serverSid = Get-Sid $server.StartName
$administrators = @(Get-LocalGroupMember -SID 'S-1-5-32-544' -ErrorAction SilentlyContinue | ForEach-Object { $_.SID.Value }) + 'S-1-5-18'

Write-Output '== Web server'
Show-Check "it does not run as an administrator" ($serverSid -notin $administrators) $server.StartName
Test-Writers $ProgramDirectory
foreach ($file in Get-ChildItem -LiteralPath $ProgramDirectory -Filter *.exe) { Test-Writers $file.FullName }
foreach ($folder in 'conf', 'logs', 'run', 'temp', 'php') {
    $path = Join-Path $DataDirectory $folder
    $open = @(Find-Access $path $groups ($readRights -bor $writeRights))
    Show-Check "ordinary users have no access to $path" ($open.Count -eq 0) (($open | Select-Object -First 5) -join ', ')
}
$changeable = @(Find-Access (Join-Path $DataDirectory 'conf') @($serverSid) $writeRights)
Show-Check 'the web server cannot change its own configuration' ($changeable.Count -eq 0) (($changeable | Select-Object -First 5) -join ', ')

$all = @(Get-CimInstance Win32_Service -Filter "Name LIKE 'NETWebServerPhp-%'" | ForEach-Object {
    $pool = $_.Name.Substring('NETWebServerPhp-'.Length)
    $saved = Join-Path $DataDirectory "php\$pool\site-permissions.txt"
    [pscustomobject]@{
        Pool = $pool; Service = $_.Name; Account = $_.StartName; Sid = Get-Sid $_.StartName
        # The service has an identity of its own even when it runs as another account.
        Sids = @((Get-Sid $_.StartName), (Get-Sid "NT SERVICE\$($_.Name)")) | Select-Object -Unique
        Site = $(if (Test-Path -LiteralPath $saved) { [IO.File]::ReadAllLines($saved)[0] })
    }
})
$chosen = @($all | Where-Object Pool -like $Name)
if ($Name -ne '*' -and $chosen.Count -eq 0) { throw "There is no pool $Name." }

foreach ($pool in $chosen) {
    Write-Output "== Pool $($pool.Pool), which runs as $($pool.Account)"
    Show-Check 'its account is not an administrator, nor the web server' ($pool.Sid -notin ($administrators + $serverSid + 'S-1-5-19' + 'S-1-5-20'))
    $shared = @($all | Where-Object { $_.Pool -ne $pool.Pool -and $_.Sid -eq $pool.Sid } | ForEach-Object Pool)
    Show-Check 'no other pool has the same account' ($shared.Count -eq 0) ($shared -join ', ')
    $key = Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$($pool.Service)"
    $privileges = @(if ($key.PSObject.Properties['RequiredPrivileges']) { $key.RequiredPrivileges | Where-Object { $_ } } else { 'the usual ones of a service' })
    Show-Check 'it has no privileges' (($privileges -join ',') -eq 'SeChangeNotifyPrivilege') ($privileges -join ', ')
    Show-Check 'the service has an identity of its own' ($key.PSObject.Properties['ServiceSidType'] -and $key.ServiceSidType -in 1, 3)

    $own = Join-Path $DataDirectory "php\$($pool.Pool)"
    $conf = Join-Path $DataDirectory "conf\php\$($pool.Pool).conf"
    foreach ($folder in 'conf', 'logs', 'run', 'temp', 'php') {
        $path = Join-Path $DataDirectory $folder
        $open = @(Find-Access $path $pool.Sids ($readRights -bor $writeRights) $own | Where-Object { $_ -ne $conf })
        Show-Check "it has no access to $path, except to what is its own" ($open.Count -eq 0) (($open | Select-Object -First 5) -join ', ')
    }
    Show-Check 'it cannot change its settings' (-not (Test-Access $conf $pool.Sids $writeRights))

    $php = [regex]::Match([IO.File]::ReadAllText($conf), '(?m)^\s*binary\s+"([^"]+)"').Groups[1].Value.Replace('/', '\')
    $problem = $null
    try { Assert-ProtectedProgram $php } catch { $problem = "$_" }
    Show-Check "only administrators can change $php" (-not $problem) $problem

    if ($pool.Site -and (Test-Path -LiteralPath $pool.Site)) {
        $others = @($all | Where-Object { $_.Pool -ne $pool.Pool -and $_.Site -ne $pool.Site } | ForEach-Object Sids)
        $open = @(Find-Access $pool.Site ($groups + $others) ($readRights -bor $writeRights))
        Show-Check "no other pool or user can use $($pool.Site)" ($open.Count -eq 0) (($open | Select-Object -First 5) -join ', ')
        if (Test-Access $pool.Site $pool.Sids $writeRights) {
            Write-Output "note   PHP can change its own program files in $($pool.Site)"
        }
        else {
            # Only the topmost folder of each branch is interesting.
            $last = $null
            foreach ($folder in @(Get-ChildItem -LiteralPath $pool.Site -Recurse -Directory -Force | ForEach-Object FullName | Sort-Object { "$_\" })) {
                if ($last -and "$folder\".StartsWith("$last\")) { continue }
                if (Test-Access $folder $pool.Sids $writeRights) {
                    $last = $folder
                    Write-Output "note   PHP can write to $folder; `"php_deny`" must name it"
                }
            }
        }
    }
}

if ($failures) { Write-Output "$failures checks failed."; exit 1 }
Write-Output 'Everything is as it should be.'
