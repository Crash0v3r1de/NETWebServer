# Opens an address in a new headless browser without earlier data.
param([ValidateSet('chrome', 'firefox')][string]$Browser, [string]$Url, [int]$Seconds = 300)
$profileFolder = Join-Path $env:TEMP ([Guid]::NewGuid())
New-Item -ItemType Directory $profileFolder | Out-Null
$name = ([Uri]$Url).Host
if ($Browser -eq 'chrome') {
    # See open.sh for the list of names.
    $program = "$env:ProgramFiles\Google\Chrome\Application\chrome.exe"
    $arguments = "--headless=new --user-data-dir=`"$profileFolder`" --no-first-run --disable-gpu --disable-component-update --origin-to-force-quic-on=${name}:1 `"$Url`""
} else {
    Copy-Item "$PSScriptRoot\firefox.js" "$profileFolder\user.js"
    $program = "$env:ProgramFiles\Mozilla Firefox\firefox.exe"
    $arguments = "--headless --no-remote --wait-for-browser --profile `"$profileFolder`" `"$Url`""
}
$process = Start-Process $program $arguments -PassThru
if ($process.WaitForExit($Seconds * 1000)) { "$Browser ended" } else { "$Browser stopped after $Seconds s"; taskkill /pid $process.Id /t /f | Out-Null }
Start-Sleep 1
Remove-Item $profileFolder -Recurse -Force -ErrorAction SilentlyContinue
