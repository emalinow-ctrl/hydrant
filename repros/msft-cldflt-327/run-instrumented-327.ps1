#Requires -Version 7
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Records the environment, builds the instrumented repro, and runs the cldflt.sys Error 327
    matrix twice (Run A: default settings; Run B: one Microsoft Defender path exclusion on the
    test sync-root folder only), saving raw output under results-<date>\.

.DESCRIPTION
    Run from an elevated PowerShell 7 window. Steps that need elevation are marked [ELEVATED]:
      - fltmc filters / fltmc unload hydrantflt
      - Add-MpPreference / Remove-MpPreference / Get-MpPreference
    Everything else (build, the repro itself) does not need elevation.

    The Defender exclusion is added for -TestRoot only and is removed in a finally block,
    so it is removed even if Run B fails or is interrupted with Ctrl+C.

    Two passes are expected on a machine where Defender is normally off:
      Pass 1 (Defender off):  Run A  (no real-time scanner)          -> run-A-*.txt / .log
      Pass 2 (Defender on):   Run A2 (Defender on, no exclusion)     -> run-A2-*.txt / .log
                              Run B  (Defender on, one exclusion)    -> run-B-*.txt / .log
    Each run writes its own files, so pass 2 never overwrites pass 1. The script never changes
    Defender settings other than adding and removing the single test-folder exclusion.

    The no-exclusion run always runs. Run B runs only when Microsoft Defender is the active real-time scanner
    (AMRunningMode = Normal and RealTimeProtectionEnabled = True). Otherwise an exclusion would
    change nothing, so Run B is skipped and run-B-skipped.txt records why. environment.txt
    also lists the antivirus products Windows Security Center reports and the loaded minifilters.

    An existing environment.txt is never overwritten: it is renamed to environment-<time>.txt.

    Output files (in results-<date>\):
      environment.txt          OS build, cldflt.sys version, fltmc filters, Defender status
      run-A-console.txt        raw stdout/stderr of Run A (the policy matrix)
      run-A-diag.log           per-event diagnostics of Run A (FETCH_DATA, RANGES, CASE, READER)
      run-B-console.txt        same for Run B
      run-B-diag.log
      run-B-exclusion.txt      proof the exclusion was present during Run B and removed afterwards
#>
[CmdletBinding()]
param(
    [string] $TestRoot = (Join-Path $env:TEMP "cldflt327-test"),
    [string] $ResultsDir = (Join-Path $PSScriptRoot "results-2026-12-31"),
    [switch] $SkipBuild
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$ReproDir = $PSScriptRoot
$Exe = Join-Path $ReproDir "bin\repro_cldflt_327.exe"
New-Item -ItemType Directory -Force $ResultsDir | Out-Null
$TestRoot = [System.IO.Path]::GetFullPath($TestRoot)

function Write-Section([string] $File, [string] $Title, $Value) {
    Add-Content -Path $File -Value "== $Title" -Encoding utf8
    Add-Content -Path $File -Value (($Value | Out-String).TrimEnd()) -Encoding utf8
    Add-Content -Path $File -Value "" -Encoding utf8
}

# ---------------------------------------------------------------- 1. Environment
$envFile = Join-Path $ResultsDir "environment.txt"
if (Test-Path $envFile) {
    $stamp = (Get-Item $envFile).LastWriteTime.ToString("yyyy-MM-ddTHHmmss")
    Move-Item $envFile (Join-Path $ResultsDir "environment-$stamp.txt")
}
Set-Content -Path $envFile -Value "Recorded $(Get-Date -Format o)" -Encoding utf8

Write-Section $envFile "[Environment]::OSVersion" ([Environment]::OSVersion | Format-List * | Out-String)
$cv = Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion"
Write-Section $envFile "CurrentVersion registry" ("ProductName=$($cv.ProductName)`nDisplayVersion=$($cv.DisplayVersion)`nCurrentBuild=$($cv.CurrentBuild)`nUBR=$($cv.UBR)`nBuildLabEx=$($cv.BuildLabEx)")

$cldflt = Get-Item (Join-Path $env:SystemRoot "System32\drivers\cldflt.sys")
Write-Section $envFile "cldflt.sys version" ("FileVersion=$($cldflt.VersionInfo.FileVersion)`nFileVersionRaw=$($cldflt.VersionInfo.FileVersionRaw)`nProductVersion=$($cldflt.VersionInfo.ProductVersion)`nLastWriteTimeUtc=$($cldflt.LastWriteTimeUtc.ToString('o'))")

# [ELEVATED] fltmc
$filters = (fltmc filters | Out-String)
Write-Section $envFile "fltmc filters (before)" $filters
if ($filters -match '(?im)^\s*hydrantflt\b') {
    Write-Host "== hydrantflt is loaded; unloading it for stock cldflt behaviour..." -ForegroundColor Yellow
    fltmc unload hydrantflt                                              # [ELEVATED]
    $filters = (fltmc filters | Out-String)                              # [ELEVATED]
    Write-Section $envFile "fltmc filters (after fltmc unload hydrantflt)" $filters
    if ($filters -match '(?im)^\s*hydrantflt\b') { throw "hydrantflt is still loaded; stopping." }
}
Write-Section $envFile "hydrantflt loaded" "No"

$defenderActive = $false
$defenderReason = ""
try {
    $mp = Get-MpComputerStatus                                           # [ELEVATED]
    Write-Section $envFile "Defender status" ($mp | Select-Object AMProductVersion, AMEngineVersion, AntivirusSignatureVersion, AMRunningMode, RealTimeProtectionEnabled, OnAccessProtectionEnabled, IsTamperProtected | Format-List | Out-String)
    if ($mp.AMRunningMode -eq "Normal" -and $mp.RealTimeProtectionEnabled) {
        $defenderActive = $true
    } else {
        $defenderReason = "Defender is not the active real-time scanner: AMRunningMode=$($mp.AMRunningMode), RealTimeProtectionEnabled=$($mp.RealTimeProtectionEnabled)."
    }
} catch {
    $defenderReason = "Get-MpComputerStatus failed: $($_.Exception.Message)"
    Write-Section $envFile "Defender status" $defenderReason
}
try {
    $svc = Get-Service WinDefend -ErrorAction Stop
    Write-Section $envFile "WinDefend service" "Status=$($svc.Status) StartType=$($svc.StartType)"
} catch {
    Write-Section $envFile "WinDefend service" "Not found: $($_.Exception.Message)"
}
try {
    $av = Get-CimInstance -Namespace root/SecurityCenter2 -ClassName AntiVirusProduct -ErrorAction Stop
    Write-Section $envFile "Security Center antivirus products" ($av | Select-Object displayName, pathToSignedProductExe, productState | Format-List | Out-String)
} catch {
    Write-Section $envFile "Security Center antivirus products" "Query failed: $($_.Exception.Message)"
}
$decision = if ($defenderActive) { "Run B will run (Defender real-time scanning is active)." } else { "Run B skipped. $defenderReason" }
Write-Section $envFile "Run B decision" $decision
Write-Section $envFile "Test sync-root base folder" $TestRoot

# ---------------------------------------------------------------- 2. Build
if (-not $SkipBuild) {
    & (Join-Path $ReproDir "build.ps1")
}
if (-not (Test-Path $Exe)) { throw "Missing $Exe; build failed?" }
Write-Section $envFile "repro_cldflt_327.exe SHA256" (Get-FileHash $Exe -Algorithm SHA256).Hash

# ---------------------------------------------------------------- 3. Runs
function Invoke-Run([string] $Name) {
    $console = Join-Path $ResultsDir "run-$Name-console.txt"
    $diag = Join-Path $ResultsDir "run-$Name-diag.log"
    Remove-Item $console, $diag -ErrorAction SilentlyContinue
    if (Test-Path $TestRoot) { Remove-Item $TestRoot -Recurse -Force -ErrorAction SilentlyContinue }
    New-Item -ItemType Directory -Force $TestRoot | Out-Null

    Write-Host "== Run ${Name}: $Exe --log $diag --root $TestRoot" -ForegroundColor Cyan
    & $Exe --log $diag --root $TestRoot 2>&1 | Tee-Object -FilePath $console
    "exit code: $LASTEXITCODE" | Add-Content -Path $console -Encoding utf8
}

function Test-Excluded {
    $paths = @((Get-MpPreference).ExclusionPath)                         # [ELEVATED]
    return [bool]($paths | Where-Object { $_ -and ($_.TrimEnd('\') -ieq $TestRoot.TrimEnd('\')) })
}

# Run A: default settings, no exclusion. Refuse to run if the folder is already excluded.
if ($defenderActive -and (Test-Excluded)) { throw "$TestRoot is already a Defender exclusion; remove it before Run A." }
$firstRun = if ($defenderActive) { "A2" } else { "A" }
Invoke-Run $firstRun

if (-not $defenderActive) {
    $skipFile = Join-Path $ResultsDir "run-B-skipped.txt"
    Set-Content -Path $skipFile -Value "Run B skipped $(Get-Date -Format o)" -Encoding utf8
    Add-Content -Path $skipFile -Value $defenderReason -Encoding utf8
    Add-Content -Path $skipFile -Value "No Defender exclusion was added or removed." -Encoding utf8
    Add-Content -Path $skipFile -Value "Loaded minifilters and Security Center antivirus products are in environment.txt." -Encoding utf8
    Write-Host "== $defenderReason Run B skipped." -ForegroundColor Yellow
    Write-Host "== Results saved in $ResultsDir" -ForegroundColor Green
    Get-ChildItem $ResultsDir | Format-Table Name, Length
    return
}

# Run B: one path exclusion on the test sync-root folder only, always removed afterwards.
$exclFile = Join-Path $ResultsDir "run-B-exclusion.txt"
Set-Content -Path $exclFile -Value "Exclusion path: $TestRoot" -Encoding utf8
$added = $false
try {
    New-Item -ItemType Directory -Force $TestRoot | Out-Null
    Add-MpPreference -ExclusionPath $TestRoot                           # [ELEVATED]
    $added = $true
    Start-Sleep -Seconds 5
    $present = Test-Excluded
    Add-Content -Path $exclFile -Value "Present before Run B: $present ($(Get-Date -Format o))" -Encoding utf8
    if (-not $present) { throw "Exclusion did not show up in Get-MpPreference; not running Run B." }
    Invoke-Run "B"
} finally {
    if ($added) {
        Remove-MpPreference -ExclusionPath $TestRoot                    # [ELEVATED]
        $still = Test-Excluded
        Add-Content -Path $exclFile -Value "Present after removal: $still ($(Get-Date -Format o))" -Encoding utf8
        if ($still) { Write-Warning "Exclusion for $TestRoot is still listed; remove it with: Remove-MpPreference -ExclusionPath '$TestRoot'" }
        else { Write-Host "== Defender exclusion removed." -ForegroundColor Green }
    }
    Remove-Item $TestRoot -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host ""
Write-Host "== Results saved in $ResultsDir" -ForegroundColor Green
Get-ChildItem $ResultsDir | Format-Table Name, Length
