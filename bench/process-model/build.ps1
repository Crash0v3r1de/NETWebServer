# Builds the server from the last commit with shared-listener.patch, for Windows.
param([Parameter(Mandatory)][string]$Output)
$ErrorActionPreference = 'Stop'
# The linker is found with vswhere.
$env:PATH += ";${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
$root = Split-Path (Split-Path $PSScriptRoot)
$copy = Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName())
New-Item -ItemType Directory $copy | Out-Null
try {
    git -C $root archive -o "$copy.tar" HEAD
    # Not the one of Git, which takes "C:" for the name of a computer.
    & "$env:SystemRoot\System32\tar.exe" -xf "$copy.tar" -C $copy
    git -C $copy init -q
    git -C $copy apply "$PSScriptRoot\shared-listener.patch"
    if ($LASTEXITCODE -ne 0) { throw 'the patch does not fit' }
    dotnet publish "$copy\src\Hosts\NETWebServer.Server" -c Release -r win-x64 -v quiet --nologo -m:4 -o $Output
    if ($LASTEXITCODE -ne 0) { throw 'the build failed' }
    Remove-Item "$Output\*.pdb"
}
finally {
    Remove-Item -Recurse -Force $copy, "$copy.tar"
}
