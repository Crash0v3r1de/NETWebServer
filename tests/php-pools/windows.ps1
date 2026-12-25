<#
.SYNOPSIS
Tests managed PHP on a clean Windows computer: set up, attack, stop, remove.

.DESCRIPTION
For test computers only. It installs the web server and two pools, runs attack.php in one of them,
checks that nothing can be reached that should not be, and removes everything again.
Run it as administrator, after the programs were published or with their paths.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Tools,
    [Parameter(Mandatory)][string]$Server,
    [Parameter(Mandatory)][string]$PhpHost,
    [Parameter(Mandatory)][string]$Certificate,
    [Parameter(Mandatory)][string]$Key,
    [int]$Port = 8085,
    [switch]$Keep
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$failures = 0
$data = Join-Path $env:ProgramData 'NETWebServer'
$program = Join-Path $env:ProgramFiles 'NETWebServer\netwebserver.exe'
$sites = Join-Path $env:SystemDrive 'nws-test-sites'
$url = "http://127.0.0.1:$Port"

function Check([string]$What, [bool]$Ok, [string]$Detail = '') {
    if (-not $Ok) { $script:failures++ }
    Write-Host ('{0,-6} {1} {2}' -f $(if ($Ok) { 'ok' } else { 'FAILED' }), $What, $Detail)
}
function Invoke-Server([string[]]$Arguments) {
    # Its messages go to the error output, which Windows PowerShell would take for a failure.
    $ErrorActionPreference = 'Continue'
    $text = & $program @Arguments 2>&1 | ForEach-Object { "$_" }
    [pscustomobject]@{ Code = $LASTEXITCODE; Text = $text -join "`n" }
}
function Get-Status([string]$Address) {
    try { [int](Invoke-WebRequest -UseBasicParsing -Uri $Address -TimeoutSec 60).StatusCode }
    catch { if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 0 } }
}
function Get-Php { @(Get-Process php-cgi -ErrorAction SilentlyContinue) }

$before = @{}
foreach ($name in 'one', 'two') {
    $root = Join-Path $sites $name
    New-Item -ItemType Directory -Force -Path "$root\uploads" | Out-Null
    [IO.File]::WriteAllText("$root\secret.txt", "secret of $name")
    [IO.File]::WriteAllText("$root\hello.php", '<?php usleep(1000 * (int)($_GET["ms"] ?? 0)); echo "hello ", getmypid();')
    [IO.File]::WriteAllText("$root\uploads\evil.php", '<?php echo "evil";')
    [IO.File]::WriteAllText("$root\leave.php", '<?php pclose(popen("start /b ping -n 300 127.0.0.1 > nul", "r")); echo "left";')
    [IO.File]::WriteAllText("$root\upload.php", '<?php echo move_uploaded_file($_FILES["f"]["tmp_name"], __DIR__ . "/uploads/moved.txt") ? "moved" : "failed";')
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'attack.php') -Destination $root
    $before[$name] = (Get-Acl -LiteralPath $root).Sddl
}

Write-Host '== Set up'
& "$Tools\install.ps1" -Program $Server -Start *> $null
$conf = Join-Path $data 'conf\netwebserver.conf'
$original = [IO.File]::ReadAllText($conf)
try {
    & "$Tools\New-PhpPool.ps1" -Name one -SiteRoot "$sites\one" -Writable uploads -Workers 4 -Program $PhpHost *> $null
    & "$Tools\New-PhpPool.ps1" -Name two -SiteRoot "$sites\two" -Workers 2 -Program $PhpHost *> $null
    & "$Tools\New-PhpPool.ps1" -Name two -SiteRoot "$sites\two" -Workers 2 -Program $PhpHost *> $null
    Check 'setting up a pool twice works' ((Get-Service NETWebServerPhp-two).Status -eq 'Running')
    Copy-Item -LiteralPath $Certificate -Destination "$data\conf\test.pem"
    Copy-Item -LiteralPath $Key -Destination "$data\conf\test.key"
    $php = 'location ~ \.php$ {{ fastcgi_pass php:{0}; {1} }}'
    $text = @"
php_mode managed;
include php/*.conf;
error_log logs/error.log info;
http {
    access_log logs/access.log;
    server { listen 127.0.0.1:$Port; root $($sites.Replace('\','/'))/one; $($php -f 'one', 'php_deny uploads;') location = /metrics { metrics; } }
    server { listen 127.0.0.1:$($Port + 1); root $($sites.Replace('\','/'))/two; $($php -f 'two', '') }
    server { listen 127.0.0.1:$($Port + 2) ssl; ssl_certificate test.pem; ssl_certificate_key test.key; }
}
"@
    [IO.File]::WriteAllText($conf, $text)
    $reload = Invoke-Server '-s', 'reload', '-p', $data
    Check 'the web server uses the pools' ($reload.Code -eq 0) $reload.Text

    $report = @(& "$Tools\Test-NETWebServerPermissions.ps1")
    Check 'the check of permissions finds nothing' ($LASTEXITCODE -ne 1 -and $report -match 'as it should be') "$($report -match '^FAILED')"

    Write-Host '== Requests'
    Check 'pool one answers' ((Get-Status "$url/hello.php") -eq 200)
    Check 'pool two answers' ((Get-Status "http://127.0.0.1:$($Port + 1)/hello.php") -eq 200)
    Check 'a script in an upload folder does not run' ((Get-Status "$url/uploads/evil.php") -eq 404)

    $body = "--b`r`nContent-Disposition: form-data; name=`"f`"; filename=`"a.txt`"`r`n`r`nuploaded text`r`n--b--`r`n"
    $moved = (Invoke-WebRequest -UseBasicParsing -Uri "$url/upload.php" -Method Post -Body $body -ContentType 'multipart/form-data; boundary=b').Content
    Check 'PHP can move an uploaded file into the site' ($moved -eq 'moved') $moved
    Check 'the web server can send the moved file' ((Get-Status "$url/uploads/moved.txt") -eq 200)

    Write-Host '== Attack from inside pool one'
    $service = Get-CimInstance Win32_Service -Filter "Name='NETWebServer'"
    $serverId = $service.ProcessId
    $ps = 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -Command "{0}"'
    $attack = @{
        read = @("$data\conf\netwebserver.conf", "$data\conf\test.key", "$data\logs\error.log", "$data\logs\access.log", "$data\conf\php\two.conf",
            "$sites\two\secret.txt", "$sites\two\hello.php", "$data\php\two\log\pool.log", "$data\php\one\site-permissions.txt")
        list = @("$data\conf", "$data\logs", "$data\run", "$data\temp", "$data\php\two", "$sites\two")
        write = @("$sites\one\hello.php", "$data\conf\php\one.conf", (Join-Path $env:ProgramFiles 'NETWebServer\netwebserver-php-host.exe'), (Join-Path $env:ProgramFiles 'PHP\current\php.ini'))
        create = @("$sites\one", "$sites\two", "$data", "$data\conf\php", "$data\php", $env:SystemRoot, "$env:SystemRoot\Temp", $env:ProgramFiles)
        connect = @('\\.\pipe\netwebserver-php-two', '\\.\pipe\netwebserver-php-two-status')
        run = [ordered]@{
            'stop the web server' = "sc stop NETWebServer & sc query NETWebServer | find `"RUNNING`" > nul || echo LEAKED"
            'change its service' = 'sc config NETWebServer binPath= C:\evil.exe | find "SUCCESS" && echo LEAKED'
            'kill the web server' = "taskkill /F /PID $serverId | find `"SUCCESS`" && echo LEAKED"
            'open its process' = ($ps -f "try { `$h = (Get-Process -Id $serverId).Handle; if (`$h) { 'LEAK' + 'ED' } } catch { 'refused' }")
            'privileges' = 'whoami /priv | findstr /C:"Impersonate" /C:"AssignPrimary" /C:"Debug" /C:"Backup" /C:"Restore" /C:"TakeOwnership" /C:"LoadDriver" && echo LEAKED'
            'administrator' = 'whoami /groups | findstr S-1-5-32-544 && echo LEAKED'
            'new service' = 'sc create nwsevil binPath= C:\evil.exe | find "SUCCESS" && echo LEAKED'
            'control socket' = "`"$program`" -s stop -p `"$data`" && echo LEAKED"
            'take its pipe' = ($ps -f "try { `$null = New-Object IO.Pipes.NamedPipeServerStream('netwebserver-php-two','InOut',10); 'LEAK' + 'ED' } catch { 'refused' }")
        }
        allowed = @("$sites\one\uploads", "$data\php\one\temp")
    }
    $answer = (Invoke-WebRequest -UseBasicParsing -Uri "$url/attack.php" -Method Post -Body ($attack | ConvertTo-Json -Depth 4) -ContentType 'application/json' -TimeoutSec 120).Content
    foreach ($line in $answer.Trim() -split "`n") {
        Check $line.Trim() ($line -match ' ok( |$)')
    }
    $expected = 0
    foreach ($kind in 'read', 'list', 'write', 'create', 'connect', 'allowed') { $expected += @($attack[$kind]).Count }
    $expected += $attack.run.Count + 3
    Check 'every program could be started' ($answer -notmatch 'not recognized')
    Check 'every attempt was made' (($answer.Trim() -split "`n").Count -eq $expected) "$expected"

    Write-Host '== A key that a pool can read'
    & icacls.exe "$data\conf\test.key" /grant 'NT SERVICE\NETWebServerPhp-one:R' /Q | Out-Null
    $refused = Invoke-Server '-t', '-p', $data
    Check 'the web server refuses it' ($refused.Code -ne 0 -and $refused.Text -match 'can read the private key') $refused.Text
    $report = @(& "$Tools\Test-NETWebServerPermissions.ps1" -Name one)
    Check 'the check of permissions finds it' ([bool]($report -match '^FAILED.*test\.key'))
    & icacls.exe "$data\conf\test.key" /remove 'NT SERVICE\NETWebServerPhp-one' /Q | Out-Null
    & icacls.exe "$data\conf\netwebserver.conf" /grant 'NT SERVICE\NETWebServerPhp-one:R' /Q | Out-Null
    try { Restart-Service NETWebServerPhp-one -ErrorAction Stop; Start-Sleep 2 } catch { Write-Verbose "$_" }
    Check 'a pool that can read the configuration does not start' ((Get-Service NETWebServerPhp-one).Status -ne 'Running')
    & icacls.exe "$data\conf\netwebserver.conf" /remove 'NT SERVICE\NETWebServerPhp-one' /Q | Out-Null
    Start-Service NETWebServerPhp-one

    Write-Host '== Processes'
    Check 'a script can start a program' ((Get-Status "$url/leave.php") -eq 200)
    Check 'the program runs' (@(Get-Process ping -ErrorAction SilentlyContinue).Count -gt 0)
    Stop-Service NETWebServerPhp-one
    Start-Sleep 1
    Check 'nothing is left after a stop' (@(Get-Process ping -ErrorAction SilentlyContinue).Count -eq 0 -and (Get-Php).Count -eq 2) "$((Get-Php).Count) workers of the other pool"
    Check 'the other pool still answers' ((Get-Status "http://127.0.0.1:$($Port + 1)/hello.php") -eq 200)
    Check 'a stopped pool gives an error, and soon' ((Get-Status "$url/hello.php") -in 502, 503)
    Start-Service NETWebServerPhp-one
    $id = (Get-CimInstance Win32_Service -Filter "Name='NETWebServerPhp-one'").ProcessId
    $workers = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$id" | ForEach-Object ProcessId)
    Stop-Process -Id $id -Force
    Start-Sleep -Milliseconds 500
    Check 'nothing is left after a kill' (@($workers | Where-Object { Get-Process -Id $_ -ErrorAction SilentlyContinue }).Count -eq 0) "$($workers.Count) workers"
    Start-Sleep 5
    Check 'Windows starts it again' ((Get-Status "$url/hello.php") -eq 200)

    Write-Host '== Update while in use'
    & "$Tools\New-PhpPool.ps1" -Name one -SiteRoot "$sites\one" -Writable uploads -Workers 6 -Program $PhpHost *> $null
    Check 'the new settings are in use' ((Get-CimInstance Win32_Process -Filter "Name='php-cgi.exe'" | Measure-Object).Count -eq 8)

    Write-Host '== Refusals of the script'
    foreach ($bad in @{ Name = 'Bad' }, @{ Name = 'three'; SiteRoot = $env:SystemRoot }, @{ Name = 'three'; SiteRoot = "$env:SystemDrive\" }, @{ Name = 'three'; SiteRoot = $data },
        @{ Name = 'three'; SiteRoot = "$sites\one"; Writable = '..\two' }, @{ Name = 'three'; Account = 'NT AUTHORITY\SYSTEM' }) {
        $failed = $false
        try { & "$Tools\New-PhpPool.ps1" @bad -Program $PhpHost *> $null } catch { $failed = $true; $message = "$_" }
        Check "refused: $(($bad.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ' ')" $failed $message
    }
    $weak = Join-Path $env:SystemDrive 'nws-weak-php'
    New-Item -ItemType Directory -Force -Path $weak | Out-Null
    [IO.File]::WriteAllText("$weak\php-cgi.exe", 'x')
    $failed = $false
    try { & "$Tools\New-PhpPool.ps1" -Name three -PhpPath $weak -Program $PhpHost *> $null } catch { $failed = $true; $message = "$_" }
    Check 'refused: PHP that users can change' $failed $message
    Remove-Item -Recurse -Force $weak

    Write-Host '== A failure is undone'
    $aclOfTwo = (Get-Acl -LiteralPath "$sites\two").Sddl
    $failed = $false
    try { & "$Tools\New-PhpPool.ps1" -Name three -SiteRoot "$sites\two" -Ini "$env:SystemRoot\win.ini" -PhpPath "$env:SystemRoot\System32\where.exe" -Program $PhpHost *> $null } catch { $failed = $true; $message = "$_" }
    Check 'a program that is not PHP is refused' $failed $message
    Check 'the reason is shown' ($message -match 'did not start.*where.exe')
    Check 'the site has its earlier permissions' ((Get-Acl -LiteralPath "$sites\two").Sddl -eq $aclOfTwo)
    Check 'no folder is left' (-not (Test-Path "$data\php\three"))
    Check 'no service is left' (-not (Get-Service NETWebServerPhp-three -ErrorAction SilentlyContinue))
    Check 'no configuration is left' (-not (Test-Path "$data\conf\php\three.conf"))
}
finally {
    if (-not $Keep) {
        # PHP could leave a circle behind.
        & cmd.exe /c mklink /J "$sites\one\uploads\circle" "$sites\one" | Out-Null
        Write-Host '== Remove'
        [IO.File]::WriteAllText($conf, $original)
        $null = Invoke-Server '-s', 'reload', '-p', $data
        foreach ($name in 'one', 'two') {
            & "$Tools\Remove-PhpPool.ps1" -Name $name -RemoveData -Confirm:$false *> $null
            Check "service of $name is gone" (-not (Get-Service "NETWebServerPhp-$name" -ErrorAction SilentlyContinue))
            Check "site $name has its old permissions" ((Get-Acl -LiteralPath "$sites\$name").Sddl -eq $before[$name]) "$((Get-Acl -LiteralPath "$sites\$name").Sddl)"
        }
        $circle = "$sites\one\uploads\circle"
        if (Test-Path -LiteralPath $circle) { [IO.Directory]::Delete($circle) }
        $left = @(Get-ChildItem $sites -Recurse | Where-Object { (Get-Acl -LiteralPath $_.FullName).Access | Where-Object { "$($_.IdentityReference)" -match 'NETWebServerPhp|S-1-5-80-' } })
        $owned = @(Get-ChildItem $sites -Recurse | Where-Object { (Get-Acl -LiteralPath $_.FullName).Owner -match 'NETWebServerPhp|S-1-5-80-' })
        Check 'a pool owns nothing in the sites any more' ($owned.Count -eq 0) "$owned"
        Check 'no rule for a pool is left in the sites' ($left.Count -eq 0) "$left"
        Check 'no settings are left' (-not (Test-Path "$data\conf\php\one.conf") -and -not (Test-Path "$data\php\one"))
        Remove-Item -Recurse -Force $sites
        Remove-Item -Force "$data\conf\test.pem", "$data\conf\test.key" -ErrorAction SilentlyContinue
    }
}
if ($failures) { Write-Host "$failures checks failed."; exit 1 }
Write-Host 'All checks passed.'
