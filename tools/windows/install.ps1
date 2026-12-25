<#
.SYNOPSIS
Installs or updates NETWebServer as a Windows service with its own account.

.DESCRIPTION
The service runs as "NT SERVICE\NETWebServer". Windows manages this account: it has no password,
cannot sign in, and is not an administrator. It can read the configuration and the web pages, and
write only to the log, run and temp directories.

An existing configuration is never changed. Run the script again to update the program.
Run it as administrator. With -WhatIf it only shows what it would do, and needs no privileges.

.PARAMETER Program
The published netwebserver.exe. The default is the one that tools\build\publish.ps1 made.

.PARAMETER ProgramDirectory
Where the program goes.

.PARAMETER DataDirectory
Where configuration, logs and web pages go.

.PARAMETER FirewallPorts
TCP ports to open in the Windows firewall, for example 80,443. None by default.

.PARAMETER FirewallUdpPorts
UDP ports to open in the Windows firewall, for HTTP/3. None by default.

.PARAMETER Start
Start the service now.

.EXAMPLE
tools\windows\install.ps1 -FirewallPorts 80,443 -Start
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$Program,
    [string]$ProgramDirectory = (Join-Path $env:ProgramFiles 'NETWebServer'),
    [string]$DataDirectory = (Join-Path $env:ProgramData 'NETWebServer'),
    [string[]]$FirewallPorts = @(),
    [string[]]$FirewallUdpPorts = @(),
    [switch]$Start
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$service = 'NETWebServer'
$account = "NT SERVICE\$service"

# Text, because Windows PowerShell started with -File would read 80,443 as the number 80443.
function Read-Port([string[]]$List) {
    $List -split ',' | Where-Object { $_ } | ForEach-Object {
        $number = 0
        if (-not [int]::TryParse($_.Trim(), 'None', [cultureinfo]::InvariantCulture, [ref]$number) -or $number -lt 1 -or $number -gt 65535) {
            throw "Invalid port: $_"
        }
        $number
    }
}

$ports = @{ TCP = @(Read-Port $FirewallPorts); UDP = @(Read-Port $FirewallUdpPorts) }

function Invoke-Tool([string]$Description, [string]$File, [string[]]$Arguments) {
    if ($PSCmdlet.ShouldProcess($Description, "$File $($Arguments -join ' ')")) {
        # With redirected output, Windows PowerShell would take any message for a failure.
        $ErrorActionPreference = 'Continue'
        $output = & $File @Arguments 2>&1 | ForEach-Object { "$_" }
        $ErrorActionPreference = 'Stop'
        if ($LASTEXITCODE -ne 0) {
            throw "$File failed with code ${LASTEXITCODE}: $($output -join ' ')"
        }
    }
}

function Set-Access([string]$Path, [string]$ServiceRights) {
    # /inheritance:r removes what other users get from the parent directory.
    # S-1-5-18 is SYSTEM and S-1-5-32-544 the administrators group, in every language.
    Invoke-Tool $Path 'icacls.exe' @($Path, '/inheritance:r', '/grant:r',
        '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F', "${account}:(OI)(CI)$ServiceRights", '/Q')
}

$identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $WhatIfPreference -and -not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this as administrator, or use -WhatIf to see what it does.'
}

if (-not $Program) {
    $arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') { 'arm64' } else { 'x64' }
    $root = Split-Path (Split-Path $PSScriptRoot)
    $Program = Join-Path $root "artifacts\windows\publish\NETWebServer.Server\release_win-$arch\netwebserver.exe"
    # The archive that tools\build\package.ps1 makes has the programs next to this script.
    $packed = Join-Path $PSScriptRoot 'bin\netwebserver.exe'
    if (Test-Path -LiteralPath $packed -PathType Leaf) { $Program = $packed }
}
if (-not (Test-Path -LiteralPath $Program -PathType Leaf)) {
    throw "The program was not found at $Program. Run tools\build\publish.ps1 first, or use -Program."
}

# Every user may create directories in ProgramData. One that somebody else prepared could contain
# a configuration of their choice, and its owner could change the permissions again later.
if (Test-Path -LiteralPath $DataDirectory) {
    $owner = (Get-Acl -LiteralPath $DataDirectory).GetOwner([Security.Principal.SecurityIdentifier]).Value
    if ($owner -notin 'S-1-5-18', 'S-1-5-32-544') {
        throw "$DataDirectory exists and does not belong to the administrators. Check what is in it, then delete it or change its owner."
    }
}

$config = Join-Path $DataDirectory 'conf\netwebserver.conf'
if (Test-Path -LiteralPath $config) {
    # Before the running server is stopped: it could not start again with a configuration that is not valid.
    Invoke-Tool 'Check the existing configuration' $Program @('-t', '-p', $DataDirectory)
}

$existing = Get-Service -Name $service -ErrorAction SilentlyContinue
$wasRunning = $existing -and $existing.Status -ne 'Stopped'
if ($wasRunning) {
    # Windows does not allow a running program to be replaced.
    Stop-Service -Name $service
}

Write-Host "== Program in $ProgramDirectory"
$target = Join-Path $ProgramDirectory 'netwebserver.exe'
New-Item -ItemType Directory -Force -Path $ProgramDirectory | Out-Null
Copy-Item -LiteralPath $Program -Destination $target -Force
# For HTTP/3.
$quic = Join-Path (Split-Path -Parent $Program) 'msquic.dll'
if (Test-Path -LiteralPath $quic -PathType Leaf) {
    Copy-Item -LiteralPath $quic -Destination $ProgramDirectory -Force
}

Write-Host '== Service'
# The quotation marks are needed: with a space in the path, Windows would otherwise look for other programs first.
$command = "`"$target`" --service -p `"$DataDirectory`""
if (-not $existing) {
    if ($PSCmdlet.ShouldProcess($service, "Create the service as $account")) {
        $created = Invoke-CimMethod -ClassName Win32_Service -MethodName Create -Arguments @{
            Name = $service; DisplayName = 'NETWebServer'; PathName = $command
            ServiceType = [byte]16; StartMode = 'Automatic'; StartName = $account; DesktopInteract = $false
        }
        if ($created.ReturnValue -ne 0) {
            throw "Windows refused to create the service (code $($created.ReturnValue))."
        }
        Set-Service -Name $service -Description 'Web server, configured in nginx syntax.'
    }
}
elseif ($PSCmdlet.ShouldProcess($service, 'Update the command line of the service')) {
    $service_object = Get-CimInstance Win32_Service -Filter "Name='$service'"
    $changed = Invoke-CimMethod -InputObject $service_object -MethodName Change -Arguments @{ PathName = $command }
    if ($changed.ReturnValue -ne 0) {
        throw "Windows refused to change the service (code $($changed.ReturnValue))."
    }
}
Invoke-Tool 'Restart after a crash' 'sc.exe' @('failure', $service, 'reset=', '86400', 'actions=', 'restart/1000/restart/5000/restart/60000')
Invoke-Tool 'Remove every privilege that is not needed' 'sc.exe' @('privs', $service, 'SeChangeNotifyPrivilege')

Write-Host "== Data in $DataDirectory"
foreach ($name in 'conf', 'logs', 'run', 'temp', 'html') {
    New-Item -ItemType Directory -Force -Path (Join-Path $DataDirectory $name) | Out-Null
}
Set-Access $DataDirectory 'RX'
foreach ($name in 'logs', 'run', 'temp') {
    Set-Access (Join-Path $DataDirectory $name) 'M'
}

if (Test-Path -LiteralPath $config) {
    Write-Host '   netwebserver.conf exists and is not changed'
}
else {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'netwebserver.conf') -Destination $config
    $page = Join-Path $DataDirectory 'html\index.html'
    if (-not (Test-Path -LiteralPath $page) -and $PSCmdlet.ShouldProcess($page, 'Write an example page')) {
        [IO.File]::WriteAllText($page, "<!DOCTYPE html><html lang=`"en`"><title>NETWebServer</title><h1>It works</h1></html>`n")
    }
}

foreach ($protocol in 'TCP', 'UDP') {
    foreach ($port in $ports[$protocol]) {
        $rule = "NETWebServer-$protocol-$port"
        if (-not (Get-NetFirewallRule -Name $rule -ErrorAction SilentlyContinue)) {
            New-NetFirewallRule -Name $rule -DisplayName "NETWebServer ($protocol $port)" -Direction Inbound -Action Allow `
                -Protocol $protocol -LocalPort $port -Program $target | Out-Null
        }
    }
}

Invoke-Tool 'Check the configuration' $target @('-t', '-p', $DataDirectory)
if ($Start -or $wasRunning) {
    if ($PSCmdlet.ShouldProcess($service, 'Start the service')) {
        Start-Service -Name $service
        Get-Service -Name $service
    }
}
else {
    Write-Host "Start it with: Start-Service $service"
}
