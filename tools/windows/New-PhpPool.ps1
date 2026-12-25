<#
.SYNOPSIS
Sets up PHP for one site: a Windows service with its own account, its folders and its permissions.

.DESCRIPTION
The service runs as "NT SERVICE\NETWebServerPhp-<name>". Windows manages this account: it has no
password, cannot sign in, and is not an administrator. PHP scripts of the site run with the rights
of this account and nothing else. They can read the site, write to the folders named with
-Writable, and cannot read the configuration, keys, logs or cache of the web server.

If the service proves that it is not separated from the web server, it refuses to start, and
everything this run has changed is undone. Run the script again to change settings or to update.
Run it as administrator. With -WhatIf it only shows what it would do.

.PARAMETER Name
The name of the pool: up to 15 of a-z, 0-9 and "-", starting with a letter.

.PARAMETER SiteRoot
The folder with the site. The pool may read it. Ordinary users of the computer no longer may.

.PARAMETER Writable
Folders inside the site that PHP may write to, such as wp-content\uploads. PHP files in them must
never run: name them in "php_deny" too. The script shows the lines for the configuration.

.PARAMETER WritableCode
Lets PHP change its own program files. WordPress needs this to update itself. It also lets every
attacker who finds a hole in the site stay there.

.PARAMETER PhpPath
php-cgi.exe, or its folder. Only administrators may be able to change it.

.PARAMETER Ini
A php.ini to use instead of the one of PHP.

.PARAMETER Account
An existing account to use instead, such as a group managed service account (DOMAIN\name$).

.PARAMETER Program
The published netwebserver-php-host.exe. The default is the one that tools\build\publish.ps1 made.

.PARAMETER ProgramDirectory
Where install.ps1 put the web server.

.PARAMETER DataDirectory
Where install.ps1 put configuration and logs.

.PARAMETER NoStart
Do not start the service. The separation is then not proved.

.EXAMPLE
tools\windows\New-PhpPool.ps1 -Name blog -SiteRoot D:\sites\blog -Writable wp-content\uploads
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)][string]$Name,
    [string]$SiteRoot,
    [string[]]$Writable = @(),
    [switch]$WritableCode,
    [string]$PhpPath = (Join-Path $env:ProgramFiles 'PHP\current'),
    [string]$Ini,
    [ValidateRange(1, 200)][int]$Workers = 8,
    [ValidateRange(1, 1000000)][int]$MaxRequests = 500,
    [ValidateRange(8, 65536)][int]$MemoryLimitMB = 256,
    [string]$Account,
    [string]$Program,
    [string]$ProgramDirectory = (Join-Path $env:ProgramFiles 'NETWebServer'),
    [string]$DataDirectory = (Join-Path $env:ProgramData 'NETWebServer'),
    [switch]$NoStart
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PhpPool.Common.ps1')

if ($Name -cnotmatch '^[a-z][a-z0-9-]{0,14}$') {
    throw "Invalid name `"$Name`". Use up to 15 of a-z, 0-9 and `"-`", and start with a letter."
}
Assert-Administrator $WhatIfPreference

$service = "NETWebServerPhp-$Name"
$usesOwnAccount = -not $Account
if ($usesOwnAccount) { $Account = "NT SERVICE\$service" }
$webServer = 'NT SERVICE\NETWebServer'
$confDirectory = Join-Path $DataDirectory 'conf\php'
$conf = Join-Path $confDirectory "$Name.conf"
$poolData = Join-Path $DataDirectory "php\$Name"
$target = Join-Path $ProgramDirectory 'netwebserver-php-host.exe'

# --- Checks. Nothing is changed before all of them have passed. ---

if (-not (Get-Service -Name NETWebServer -ErrorAction SilentlyContinue)) {
    throw 'The web server is not installed. Run tools\windows\install.ps1 first.'
}
if (-not $Program) {
    $arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }
    $root = Split-Path (Split-Path $PSScriptRoot)
    $Program = Join-Path $root "artifacts\windows\publish\NETWebServer.PhpHost\release_win-$arch\netwebserver-php-host.exe"
    # The archive that tools\build\package.ps1 makes has the programs next to this script.
    $packed = Join-Path $PSScriptRoot 'bin\netwebserver-php-host.exe'
    if (Test-Path -LiteralPath $packed -PathType Leaf) { $Program = $packed }
}
if (-not (Test-Path -LiteralPath $Program -PathType Leaf)) {
    throw "The program was not found at $Program. Run tools\build\publish.ps1 first, or use -Program."
}

if (Test-Path -LiteralPath $PhpPath -PathType Container) { $PhpPath = Join-Path $PhpPath 'php-cgi.exe' }
if (-not (Test-Path -LiteralPath $PhpPath -PathType Leaf)) {
    throw "There is no $PhpPath. Install the non-thread-safe PHP for Windows, and name its folder with -PhpPath."
}
$PhpPath = (Get-Item -LiteralPath $PhpPath).FullName
Assert-ProtectedProgram $PhpPath
if ($Ini) {
    $Ini = (Get-Item -LiteralPath $Ini).FullName
    Assert-ProtectedProgram $Ini
}

if (-not $usesOwnAccount) { Assert-HarmlessAccount $Account }

$writablePaths = @()
if ($SiteRoot) {
    $SiteRoot = Resolve-SiteRoot $SiteRoot $DataDirectory $ProgramDirectory
    foreach ($folder in $Writable) {
        $path = [IO.Path]::GetFullPath([IO.Path]::Combine($SiteRoot, $folder))
        if (-not $path.StartsWith("$SiteRoot\", [StringComparison]::OrdinalIgnoreCase)) {
            throw "-Writable $folder is not inside $SiteRoot."
        }
        if (Test-Path -LiteralPath $path) { Assert-NoLink $path }
        $writablePaths += $path
    }
}
elseif ($Writable -or $WritableCode) {
    throw '-Writable and -WritableCode need -SiteRoot.'
}
foreach ($text in @($PhpPath, $Ini, $poolData)) {
    # These go into the configuration in quotation marks, where only these characters have a meaning.
    if ($text -match '["$\r\n{};]') { throw "The path $text has a character that cannot be used in the configuration." }
}

# --- Changes. Each one adds how to undo it. ---

$undo = New-Object 'System.Collections.Generic.Stack[scriptblock]'
# A closure does not see the functions of this script.
$restore = ${function:Restore-Permissions}
$existing = Get-Service -Name $service -ErrorAction SilentlyContinue
try {
    Write-Host "== Program in $ProgramDirectory"
    # The program is shared by all pools, and Windows does not replace a program that is running.
    $isSame = (Test-Path -LiteralPath $target) -and (Get-FileHash -LiteralPath $target).Hash -eq (Get-FileHash -LiteralPath $Program).Hash
    $restart = @()
    if (-not $isSame) {
        $restart = @(Get-Service -Name 'NETWebServerPhp-*' | Where-Object Status -ne 'Stopped' | ForEach-Object Name)
        foreach ($other in $restart) {
            if ($PSCmdlet.ShouldProcess($other, 'Stop the pool to update its program')) { Stop-Service -Name $other }
        }
        Copy-Item -LiteralPath $Program -Destination $target -Force
    }

    Write-Host "== Configuration in $conf"
    if (-not (Test-Path -LiteralPath $confDirectory)) { New-Item -ItemType Directory -Path $confDirectory | Out-Null }
    $lines = @(
        "# Made by tools\windows\New-PhpPool.ps1. The account of the pool can read this file, so keep passwords out of it."
        "php_pool $Name {"
        "    binary        `"$($PhpPath.Replace('\', '/'))`";"
        if ($Ini) { "    ini           `"$($Ini.Replace('\', '/'))`";" }
        "    workers       $Workers;"
        "    max_requests  $MaxRequests;"
        "    memory_limit  ${MemoryLimitMB}m;"
        "    data          `"$($poolData.Replace('\', '/'))`";"
        if (-not $usesOwnAccount) { "    account       `"$($Account.Replace('\', '\\'))`";" }
        '}'
    )
    if ($PSCmdlet.ShouldProcess($conf, 'Write the settings of the pool')) {
        if (Test-Path -LiteralPath $conf) {
            $oldText = [IO.File]::ReadAllText($conf)
            $undo.Push({ [IO.File]::WriteAllText($conf, $oldText) }.GetNewClosure())
        }
        else {
            $undo.Push({ Remove-Item -LiteralPath $conf -ErrorAction SilentlyContinue }.GetNewClosure())
        }
        [IO.File]::WriteAllText($conf, ($lines -join "`n") + "`n")
    }

    Write-Host "== Service $service"
    $command = "`"$target`" --service --pool $Name -c `"$conf`" -p `"$DataDirectory`""
    if (-not $existing) {
        if ($PSCmdlet.ShouldProcess($service, "Create the service as $Account")) {
            New-PoolService $service $Name $command $Account
            $undo.Push({ Stop-Service -Name $service -ErrorAction SilentlyContinue; & sc.exe delete $service | Out-Null }.GetNewClosure())
        }
    }
    elseif ($PSCmdlet.ShouldProcess($service, 'Update the service')) {
        Update-PoolService $service $command $Account
    }
    # Windows removes every other privilege when it starts the service, also the one that lets a
    # service act as somebody who connects to it.
    Invoke-Tool $PSCmdlet 'Remove every privilege that is not needed' 'sc.exe' @('privs', $service, 'SeChangeNotifyPrivilege')
    # "Restricted" also blocks writing wherever the service itself was not named, for example to
    # folders that are open to every user. Folders name another account, so there it cannot be used.
    $identity = if ($usesOwnAccount) { 'restricted' } else { 'unrestricted' }
    Invoke-Tool $PSCmdlet 'Give the service an identity of its own' 'sc.exe' @('sidtype', $service, $identity)
    Invoke-Tool $PSCmdlet 'Restart after a crash' 'sc.exe' @('failure', $service, 'reset=', '86400', 'actions=', 'restart/1000/restart/5000/restart/60000')
    Invoke-Tool $PSCmdlet 'Restart after an error too' 'sc.exe' @('failureflag', $service, '1')

    Write-Host "== Folders of the pool in $poolData"
    if (-not $WhatIfPreference -and -not (Test-Path -LiteralPath $poolData)) {
        $undo.Push({ Remove-Item -LiteralPath $poolData -Recurse -Force -ErrorAction SilentlyContinue }.GetNewClosure())
    }
    foreach ($folder in $poolData, (Join-Path $poolData 'temp'), (Join-Path $poolData 'sessions'), (Join-Path $poolData 'log')) {
        New-Item -ItemType Directory -Force -Path $folder | Out-Null
    }
    Set-OnlyAccess $PSCmdlet (Join-Path $DataDirectory 'php') @()
    Set-OnlyAccess $PSCmdlet $poolData @("${Account}:(OI)(CI)M")
    Invoke-Tool $PSCmdlet 'Let the web server read the log' 'icacls.exe' @((Join-Path $poolData 'log'), '/grant', "${webServer}:(OI)(CI)RX", '/Q')
    # A moved file keeps its permissions on Windows. Without this rule the web server could not send a
    # file that was uploaded and then moved into the site. It covers files only, not the list of them.
    $temp = Join-Path $poolData 'temp'
    Invoke-Tool $PSCmdlet 'Let the web server read uploads after a move' 'icacls.exe' @($temp, '/grant', "${webServer}:(OI)(IO)R", '/Q')
    Set-OnlyAccess $PSCmdlet $conf @("${webServer}:R", "${Account}:R") -File

    if ($SiteRoot) {
        Write-Host "== Permissions of $SiteRoot"
        $saved = Join-Path $poolData 'site-permissions.txt'
        if (-not (Test-Path -LiteralPath $saved)) {
            # Only the folder itself is changed, everything in it inherits. Remove-PhpPool.ps1 restores this.
            if ($PSCmdlet.ShouldProcess($saved, 'Remember the old permissions')) {
                [IO.File]::WriteAllText($saved, "$SiteRoot`n$((Get-Acl -LiteralPath $SiteRoot).Sddl)`n")
                Set-OnlyAccess $PSCmdlet $saved @() -File
            }
        }
        if ($PSCmdlet.ShouldProcess($SiteRoot, 'Change the permissions')) {
            $oldAcl = (Get-Acl -LiteralPath $SiteRoot).Sddl
            $undo.Push({ & $restore $SiteRoot $oldAcl }.GetNewClosure())
        }
        # Copies what is inherited, then takes ordinary users out. Accounts that were named stay.
        Invoke-Tool $PSCmdlet $SiteRoot 'icacls.exe' @($SiteRoot, '/inheritance:d', '/Q')
        Invoke-Tool $PSCmdlet $SiteRoot 'icacls.exe' @($SiteRoot, '/remove:g', '*S-1-5-32-545', '*S-1-1-0', '*S-1-5-11', '/Q')
        $siteRights = if ($WritableCode) { 'M' } else { 'RX' }
        Invoke-Tool $PSCmdlet $SiteRoot 'icacls.exe' @($SiteRoot, '/grant:r', '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F',
            "${webServer}:(OI)(CI)RX", "${Account}:(OI)(CI)$siteRights", '/Q')
        foreach ($path in $writablePaths) {
            New-Item -ItemType Directory -Force -Path $path | Out-Null
            Invoke-Tool $PSCmdlet $path 'icacls.exe' @($path, '/grant:r', "${Account}:(OI)(CI)M", '/Q')
        }
    }

    if (-not $NoStart) {
        Write-Host '== Start, which also proves the separation'
        if ($PSCmdlet.ShouldProcess($service, 'Start the service')) {
            $since = Get-Date
            try {
                if ($existing -and (Get-Service -Name $service).Status -ne 'Stopped') { Restart-Service -Name $service }
                else { Start-Service -Name $service }
                (Get-Service -Name $service).WaitForStatus('Running', [TimeSpan]::FromSeconds(60))
            }
            catch {
                $reason = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $since } -ErrorAction SilentlyContinue |
                    Where-Object ProviderName -eq $service | ForEach-Object { $_.Properties.Value -join ' ' } | Select-Object -Unique
                throw "The service did not start. $($reason -join ' ')"
            }
        }
    }
    foreach ($other in $restart | Where-Object { $_ -ne $service }) {
        if ($PSCmdlet.ShouldProcess($other, 'Start the pool again')) { Start-Service -Name $other }
    }
}
catch {
    $problem = $_
    if ($undo.Count -gt 0) {
        Write-Host '== Undoing the changes'
        while ($undo.Count -gt 0) {
            try { & $undo.Pop() } catch { Write-Warning "Could not undo one change: $_" }
        }
    }
    throw $problem
}

if ($WhatIfPreference) { return }
if ($WritableCode) { Write-Warning 'PHP can change its own program files. A hole in the site is then a way to stay in it.' }
$site = if ($SiteRoot) { $SiteRoot.Replace('\', '/') } else { 'C:/path/of/the/site' }
Write-Host @"

The pool "$Name" is ready. It runs as $Account.
To use it, netwebserver.conf needs these lines outside of "http", once for all pools:

    php_mode managed;
    include  php/*.conf;

and the site needs a location for PHP:

    root $site;
    location ~ \.php`$ {
        fastcgi_pass php:$Name;$(if ($Writable) { "`n        php_deny     $(($writablePaths | ForEach-Object { '"' + $_.Substring($SiteRoot.Length + 1).Replace('\', '/').Trim('/') + '"' }) -join ' ');" })
    }

Then: & "$(Join-Path $ProgramDirectory 'netwebserver.exe')" -s reload -p "$DataDirectory"
Log of PHP: $(Join-Path $poolData 'log\pool.log')
"@
