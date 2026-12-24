<#
.SYNOPSIS
  Compares the HTTP engines. See docs/benchmarks/README.md.
.DESCRIPTION
  In the repository it first builds a self-contained test package in artifacts\windows\bench-package.
  Copy that folder to the test machines; this script is in it and then needs nothing else.
.PARAMETER Role
  local (default): everything on this machine, for development only.
  server: machine A, which runs the engines. load: machine B, which makes the load.
.PARAMETER Listen
  Server role: the address of this machine on the test network.
.PARAMETER Client
  Server role: the address of the load machine. Other addresses are then refused.
.PARAMETER Server
  Load role: the address machine A shows.
.PARAMETER Code
  Load role: the one-time code machine A shows.
.PARAMETER Check
  Check the network, processors and noise, and stop.
.PARAMETER Estimate
  Show how long the run will take, and stop.
.PARAMETER Security
  Only send malformed requests to every engine, and stop.
.PARAMETER Quick
  A few minutes, for development. The report is marked as not valid for decisions.
.PARAMETER Subjects
  Test only these, for example kestrel,kestrel_again.
.PARAMETER Nginx
  Path of an nginx program, for the reference results.
.PARAMETER IgnoreNoise
  Go on although the machine is too noisy. The report is then not valid for decisions.
.PARAMETER Package
  Only build the package.
.PARAMETER NoBuild
  Use the package that was built before.
.PARAMETER ServerGC
  Build every subject with the server garbage collector instead of the workstation one.
#>
[CmdletBinding()]
param(
    [ValidateSet('local', 'server', 'load')][string]$Role = 'local',
    [string]$Listen, [string]$Client, [string]$Server, [string]$Code,
    [switch]$Check, [switch]$Estimate, [switch]$Security, [switch]$Quick, [string[]]$Subjects, [string]$Nginx, [switch]$IgnoreNoise,
    [switch]$Package, [switch]$NoBuild, [switch]$ServerGC
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$inPackage = Test-Path "$root\bin\nws-bench.exe"
$packageRoot = if ($inPackage) { $root } else { "$root\artifacts\windows\bench-package" }

function Invoke-Step([string]$Name, [scriptblock]$Action) {
    Write-Host "== $Name"
    & $Action
    if ($LASTEXITCODE -ne 0) { throw "$Name failed with exit code $LASTEXITCODE" }
}

function Install-LoadTools([string]$Folder) {
    New-Item -ItemType Directory -Force $Folder | Out-Null
    if (-not (Test-Path "$Folder\oha.exe")) {
        $env:CARGO_TARGET_DIR = "$root\artifacts\windows\oha-build"
        try {
            Invoke-Step 'Build the load tool oha (takes some minutes, once)' {
                cargo install oha --version 1.17.0 --locked --no-track --root "$Folder\oha-install"
            }
            Move-Item "$Folder\oha-install\bin\oha.exe" "$Folder\oha.exe"
        }
        finally {
            Remove-Item Env:CARGO_TARGET_DIR
            Remove-Item "$Folder\oha-install", "$root\artifacts\windows\oha-build" -Recurse -Force -ErrorAction Ignore
        }
    }
    if (-not (Test-Path "$Folder\bombardier.exe")) {
        $env:GOBIN = $Folder
        try { Invoke-Step 'Build the load tool bombardier' { go install github.com/codesenberg/bombardier@v1.2.6 } }
        finally { Remove-Item Env:GOBIN }
    }
}

function New-TestPackage {
    # The native linker is found with vswhere, which is often not on PATH.
    $installer = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
    if ((Test-Path "$installer\vswhere.exe") -and ($env:PATH -notlike "*$installer*")) { $env:PATH = "$env:PATH;$installer" }
    $commit = git -C $root rev-parse --short=12 HEAD
    if (git -C $root status --porcelain) { $commit += '-modified' }

    $tools = "$root\artifacts\windows\bench-tools"
    Install-LoadTools $tools
    foreach ($folder in 'bin', 'tools', 'bench') { Remove-Item "$root\artifacts\windows\bench-package\$folder" -Recurse -Force -ErrorAction Ignore }
    New-Item -ItemType Directory -Force "$packageRoot\bin", "$packageRoot\tools\build", "$packageRoot\bench" | Out-Null

    # Every engine that exists, and the runner. All get the same settings. Their own build folder
    # keeps them apart from a normal build that may be running.
    foreach ($name in 'Runner', 'Kestrel', 'Own', 'Hybrid') {
        $project = "$root\bench\NETWebServer.Bench.$name"
        if (-not (Test-Path $project)) { Write-Host "== $name does not exist yet; left out"; continue }
        $output = "$root\artifacts\windows\bench-publish\$name"
        Invoke-Step "Publish $name" {
            dotnet publish $project -c Release -r win-x64 -o $output -v quiet --nologo `
                "-p:ArtifactsPath=$root\artifacts\windows\bench-build" "-p:SourceRevisionId=$commit" `
                "-p:BenchServerGC=$($ServerGC.ToString().ToLowerInvariant())"
        }
        Copy-Item "$output\nws-bench*.exe" "$packageRoot\bin"
    }

    Copy-Item "$tools\*.exe" "$packageRoot\tools"
    Copy-Item "$root\bench\*.conf" "$packageRoot\bench"
    Copy-Item "$root\bench\requests" "$packageRoot\bench\requests" -Recurse
    Copy-Item "$PSScriptRoot\compare-engines.*" "$packageRoot\tools\build"
    Copy-Item "$root\docs\benchmarks\README.md" "$packageRoot\README.md"
    Write-Host "Test package: $packageRoot"
}

if (-not $inPackage -and -not $NoBuild) { New-TestPackage }
if ($Package) { return }

$arguments = @($Role)
if (-not $inPackage) { $arguments += '--results', "$root\bench\results" }
if ($Role -eq 'server') {
    if ($Listen) { $arguments += '--listen', $Listen }
    if ($Client) { $arguments += '--client', $Client }
}
if ($Role -eq 'load') {
    if ($Server) { $arguments += '--server', $Server }
    if ($Code) { $arguments += '--code', $Code }
}
if ($Check) { $arguments += '--check' }
if ($Estimate) { $arguments += '--estimate' }
if ($Security) { $arguments += '--security' }
if ($Quick) { $arguments += '--quick' }
if ($Subjects) { $arguments += '--subjects', ($Subjects -join ',') }
if ($Nginx) { $arguments += '--nginx', $Nginx }
if ($IgnoreNoise) { $arguments += '--ignore-noise' }
& "$packageRoot\bin\nws-bench.exe" @arguments
exit $LASTEXITCODE
