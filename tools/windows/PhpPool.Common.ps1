# Functions that the scripts for PHP pools share. Not meant to be run by itself.

function Assert-Administrator([bool]$IsPreview) {
    $identity = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not $IsPreview -and -not $identity.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this as administrator, or use -WhatIf to see what it does.'
    }
}

function Invoke-Tool($Cmdlet, [string]$Description, [string]$File, [string[]]$Arguments) {
    if ($Cmdlet.ShouldProcess($Description, "$File $($Arguments -join ' ')")) {
        # With redirected output, Windows PowerShell would take any message for a failure.
        $ErrorActionPreference = 'Continue'
        $output = & $File @Arguments 2>&1 | ForEach-Object { "$_" }
        $ErrorActionPreference = 'Stop'
        if ($LASTEXITCODE -ne 0) {
            throw "$File failed with code ${LASTEXITCODE}: $($output -join ' ')"
        }
    }
}

# Gives access to SYSTEM, administrators and the named accounts, and to nobody else.
function Set-OnlyAccess($Cmdlet, [string]$Path, [string[]]$Grants, [switch]$File) {
    $inherit = if ($File) { '' } else { '(OI)(CI)' }
    $all = @("*S-1-5-18:${inherit}F", "*S-1-5-32-544:${inherit}F") + $Grants
    # Everything that was allowed by name before goes too, or an old account would keep its rights.
    if ((Test-Path -LiteralPath $Path) -and $Cmdlet.ShouldProcess($Path, 'Remove other accounts')) {
        $acl = Get-Acl -LiteralPath $Path
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($rule in @($acl.Access)) { [void]$acl.RemoveAccessRule($rule) }
        foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
            $flags = if ($File) { 'None' } else { 'ContainerInherit, ObjectInherit' }
            $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier $sid), 'FullControl', $flags, 'None', 'Allow')))
        }
        $acl.SetOwner((New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544'))
        Set-Acl -LiteralPath $Path -AclObject $acl
    }
    Invoke-Tool $Cmdlet $Path 'icacls.exe' (@($Path, '/grant:r') + $all + '/Q')
}

function Restore-Permissions([string]$Path, [string]$Sddl) {
    $acl = Get-Acl -LiteralPath $Path
    # Only the access list: Windows does not let everybody set the owner.
    $acl.SetSecurityDescriptorSddlForm($Sddl, [Security.AccessControl.AccessControlSections]::Access)
    Set-Acl -LiteralPath $Path -AclObject $acl
}

# Everything in a folder. It does not enter links: PHP can make them, also in a circle.
function Get-ItemWithoutLink([string]$Path) {
    $open = New-Object 'System.Collections.Generic.Stack[string]'
    $open.Push($Path)
    while ($open.Count -gt 0) {
        foreach ($item in Get-ChildItem -LiteralPath $open.Pop() -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            if ($item.PSIsContainer) { $open.Push($item.FullName) }
            $item
        }
    }
}

# Rules that let somebody other than administrators change a file or folder.
function Get-UnsafeWriter([string]$Path) {
    # SYSTEM, administrators, TrustedInstaller, and "creator owner", which only passes rights on.
    $trusted = 'S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464', 'S-1-3-0'
    # Write, delete, change permissions, take ownership; and "generic all" and "generic write".
    $changes = 0x2 -bor 0x4 -bor 0x40 -bor 0x10000 -bor 0x40000 -bor 0x80000 -bor 0x10000000 -bor 0x40000000
    $acl = Get-Acl -LiteralPath $Path
    $owner = $acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    if ($owner -notin $trusted) { "the owner $owner" }
    foreach ($rule in $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
        if ($rule.AccessControlType -eq 'Allow' -and -not ($rule.PropagationFlags -band 2) -and ([long]$rule.FileSystemRights -band $changes) -and $rule.IdentityReference.Value -notin $trusted) {
            try { $rule.IdentityReference.Translate([Security.Principal.NTAccount]).Value } catch { $rule.IdentityReference.Value }
        }
    }
}

# Whoever can change PHP, or put another folder in its place, can run any code in every pool.
function Assert-ProtectedProgram([string]$File) {
    $paths = New-Object System.Collections.Generic.List[string]
    $paths.Add($File)
    for ($folder = [IO.Path]::GetDirectoryName($File); $folder -and [IO.Path]::GetDirectoryName($folder); $folder = [IO.Path]::GetDirectoryName($folder)) {
        $paths.Add($folder)
        $item = Get-Item -LiteralPath $folder -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
            # Behind a link both sides count.
            $target = @($item.Target)[0]
            if (-not $target) { throw "$folder is a link that cannot be followed." }
            $paths.Add($target)
            $paths.Add((Join-Path $target ([IO.Path]::GetFileName($File))))
        }
    }
    foreach ($path in $paths | Where-Object { Test-Path -LiteralPath $_ }) {
        $writer = Get-UnsafeWriter $path | Select-Object -First 1
        if ($writer) {
            throw "$path can be changed by $writer, who could then run any code as a PHP pool. Move PHP to $env:ProgramFiles, or let only administrators change it."
        }
    }
}

function Assert-NoLink([string]$Path) {
    for ($folder = $Path; $folder; $folder = [IO.Path]::GetDirectoryName($folder)) {
        if ((Test-Path -LiteralPath $folder) -and ((Get-Item -LiteralPath $folder -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "$folder is a link. Permissions must not be changed through links; name the real folder."
        }
    }
}

function Resolve-SiteRoot([string]$Path, [string]$DataDirectory, [string]$ProgramDirectory) {
    if (-not (Test-Path -LiteralPath $Path -PathType Container)) { throw "There is no folder $Path." }
    $full = (Get-Item -LiteralPath $Path).FullName.TrimEnd('\')
    Assert-NoLink $full
    if ($full -match '^[A-Za-z]:$' -or $full.StartsWith('\\')) { throw "$Path cannot be a site: it is a whole drive or on another computer." }
    $forbidden = @($env:SystemRoot, $env:ProgramFiles, ${env:ProgramFiles(x86)}, $env:ProgramData, (Join-Path $env:SystemDrive 'Users'), $DataDirectory, $ProgramDirectory) |
        Where-Object { $_ } | ForEach-Object { $_.TrimEnd('\') }
    foreach ($folder in $forbidden) {
        # The folder itself, everything above it, and everything inside the first kind.
        if ("$folder\".StartsWith("$full\", [StringComparison]::OrdinalIgnoreCase)) { throw "$Path cannot be a site: it contains $folder." }
    }
    foreach ($folder in $env:SystemRoot, (Join-Path $DataDirectory 'conf'), (Join-Path $DataDirectory 'logs'), $ProgramDirectory) {
        if ("$full\".StartsWith("$folder\", [StringComparison]::OrdinalIgnoreCase)) { throw "$Path cannot be a site: it belongs to $folder." }
    }
    $full
}

function Assert-HarmlessAccount([string]$Name) {
    try { $sid = (New-Object Security.Principal.NTAccount $Name).Translate([Security.Principal.SecurityIdentifier]) }
    catch { throw "There is no account $Name." }
    $administrators = @(Get-LocalGroupMember -SID 'S-1-5-32-544' -ErrorAction SilentlyContinue | ForEach-Object { $_.SID.Value })
    $webServer = (New-Object Security.Principal.NTAccount 'NT SERVICE\NETWebServer').Translate([Security.Principal.SecurityIdentifier]).Value
    if ($sid.Value -in @('S-1-5-18', 'S-1-5-19', 'S-1-5-20', $webServer) -or $sid.Value -in $administrators) {
        throw "$Name cannot run PHP: it is an administrator, belongs to the system, or is the account of the web server."
    }
}

function Read-ServicePassword([string]$Account) {
    # Accounts of services and group managed ones have none.
    if ($Account -like 'NT SERVICE\*' -or $Account.EndsWith('$')) { return $null }
    (Get-Credential -UserName $Account -Message 'Windows stores the password for the service. This script does not.').GetNetworkCredential().Password
}

function New-PoolService([string]$Service, [string]$Pool, [string]$Command, [string]$Account) {
    $created = Invoke-CimMethod -ClassName Win32_Service -MethodName Create -Arguments @{
        Name = $Service; DisplayName = "NETWebServer PHP ($Pool)"; PathName = $Command
        ServiceType = [byte]16; StartMode = 'Automatic'; StartName = $Account; StartPassword = (Read-ServicePassword $Account); DesktopInteract = $false
    }
    if ($created.ReturnValue -ne 0) { throw "Windows refused to create the service (code $($created.ReturnValue))." }
    Set-Service -Name $Service -Description "Runs PHP for the pool `"$Pool`" of NETWebServer."
}

function Update-PoolService([string]$Service, [string]$Command, [string]$Account) {
    $object = Get-CimInstance Win32_Service -Filter "Name='$Service'"
    $arguments = @{ PathName = $Command }
    if ($object.StartName -ne $Account) {
        $arguments.StartName = $Account
        $arguments.StartPassword = Read-ServicePassword $Account
    }
    $changed = Invoke-CimMethod -InputObject $object -MethodName Change -Arguments $arguments
    if ($changed.ReturnValue -ne 0) { throw "Windows refused to change the service (code $($changed.ReturnValue))." }
}
