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

    -ToggleDefender (opt-in): when Defender is not scanning, keep an existing Defender-off Run A
    (or run it first), record Defender's starting state, start the WinDefend service if it is
    stopped and turn real-time protection on, run A2 and B, then in a finally block remove the
    exclusion and restore the starting state. Every change is logged in defender-toggle.txt.
    If policy, a disabled service, passive mode or Tamper Protection stops it, the script changes
    nothing, logs why and what would have to be changed by hand, and skips A2 and B.

    An existing environment.txt is never overwritten: it is renamed to environment-<time>.txt.

    Output files (in results-<date>\):
      environment.txt          OS build, cldflt.sys version, fltmc filters, Defender status
      run-A-console.txt        raw stdout/stderr of Run A (the policy matrix)
      run-A-diag.log           per-event diagnostics of Run A (FETCH_DATA, RANGES, CASE, READER)
      run-B-console.txt        same for Run B
      run-B-diag.log
      run-B-exclusion.txt      proof the exclusion was present during Run B and removed afterwards
      run-A2-console.txt       Defender scanning, no exclusion (pass 2)
      run-A2-diag.log
      run-B-skipped.txt        why Run B did not run, when it did not
      defender-toggle.txt      -ToggleDefender only: starting state, every change, end state
#>
[CmdletBinding()]
param(
    [string] $TestRoot = (Join-Path $env:TEMP "cldflt327-test"),
    [string] $ResultsDir = (Join-Path $PSScriptRoot "results-2026-12-31"),
    [switch] $SkipBuild,
    [switch] $ToggleDefender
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

function Invoke-DefenderOnRuns {
    # Run A2: Defender scanning, no exclusion. Refuse if the folder is already excluded.
    if (Test-Excluded) { throw "$TestRoot is already a Defender exclusion; remove it before Run A2." }
    Invoke-Run "A2"

    # Run B: one path exclusion on the test sync-root folder only, always removed afterwards.
    $exclFile = Join-Path $ResultsDir "run-B-exclusion.txt"
    Set-Content -Path $exclFile -Value "Exclusion path: $TestRoot" -Encoding utf8
    $added = $false
    try {
        New-Item -ItemType Directory -Force $TestRoot | Out-Null
        Add-MpPreference -ExclusionPath $TestRoot                       # [ELEVATED]
        $added = $true
        Start-Sleep -Seconds 5
        $present = Test-Excluded
        Add-Content -Path $exclFile -Value "Present before Run B: $present ($(Get-Date -Format o))" -Encoding utf8
        if (-not $present) { throw "Exclusion did not show up in Get-MpPreference; not running Run B." }
        Invoke-Run "B"
    } finally {
        if ($added) {
            Remove-MpPreference -ExclusionPath $TestRoot                # [ELEVATED]
            $still = Test-Excluded
            Add-Content -Path $exclFile -Value "Present after removal: $still ($(Get-Date -Format o))" -Encoding utf8
            if ($still) { Write-Warning "Exclusion for $TestRoot is still listed; remove it with: Remove-MpPreference -ExclusionPath '$TestRoot'" }
            else { Write-Host "== Defender exclusion removed." -ForegroundColor Green }
        }
        Remove-Item $TestRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}

function Write-RunBSkipped([string] $Reason) {
    $skipFile = Join-Path $ResultsDir "run-B-skipped.txt"
    Add-Content -Path $skipFile -Value "Run B skipped $(Get-Date -Format o)" -Encoding utf8
    Add-Content -Path $skipFile -Value $Reason -Encoding utf8
    Add-Content -Path $skipFile -Value "No Defender exclusion was added or removed." -Encoding utf8
    Add-Content -Path $skipFile -Value "Loaded minifilters and Security Center antivirus products are in environment.txt." -Encoding utf8
    Add-Content -Path $skipFile -Value "" -Encoding utf8
    Write-Host "== $Reason Run B skipped." -ForegroundColor Yellow
}

function Get-RegValue([string] $Path, [string] $Name) {
    $item = Get-ItemProperty -Path $Path -ErrorAction SilentlyContinue
    if ($null -eq $item) { return $null }
    $p = $item.PSObject.Properties[$Name]
    if ($null -eq $p) { return $null }
    return $p.Value
}

function Get-DefenderState {
    $s = [ordered]@{}
    try {
        $svc = Get-Service WinDefend -ErrorAction Stop
        $s.ServiceStatus = "$($svc.Status)"
        $s.ServiceStartType = "$($svc.StartType)"
    } catch {
        $s.ServiceStatus = "NotFound"
        $s.ServiceStartType = "NotFound"
    }
    $s.ServiceRegistryStart = Get-RegValue 'HKLM:\SYSTEM\CurrentControlSet\Services\WinDefend' 'Start'
    try {
        $mp = Get-MpComputerStatus -ErrorAction Stop
        $s.AMRunningMode = "$($mp.AMRunningMode)"
        $s.RealTimeProtectionEnabled = [bool]$mp.RealTimeProtectionEnabled
        $s.IsTamperProtected = [bool]$mp.IsTamperProtected
    } catch {
        $s.AMRunningMode = "Unavailable ($($_.Exception.Message))"
        $s.RealTimeProtectionEnabled = $false
        $s.IsTamperProtected = $null
    }
    try { $s.PrefDisableRealtimeMonitoring = [bool](Get-MpPreference -ErrorAction Stop).DisableRealtimeMonitoring }
    catch { $s.PrefDisableRealtimeMonitoring = "Unavailable ($($_.Exception.Message))" }
    $pol = 'HKLM:\SOFTWARE\Policies\Microsoft\Windows Defender'
    $s.PolicyDisableAntiSpyware = Get-RegValue $pol 'DisableAntiSpyware'
    $s.PolicyDisableAntiVirus = Get-RegValue $pol 'DisableAntiVirus'
    $s.PolicyDisableRealtimeMonitoring = Get-RegValue "$pol\Real-Time Protection" 'DisableRealtimeMonitoring'
    return [pscustomobject]$s
}

function Test-DefenderScanning($State) {
    return ($State.AMRunningMode -eq "Normal" -and $State.RealTimeProtectionEnabled -eq $true)
}

# Returns the reasons Defender cannot be turned on from this script, with what to change by hand.
function Get-DefenderBlockers($State) {
    $why = @()
    if ($State.ServiceStatus -eq "NotFound") {
        $why += "The WinDefend service is not installed. Defender cannot run on this machine as it is."
    }
    if ($State.PolicyDisableAntiSpyware -eq 1 -or $State.PolicyDisableAntiVirus -eq 1) {
        $why += "Policy turns Defender off (HKLM\SOFTWARE\Policies\Microsoft\Windows Defender: DisableAntiSpyware=$($State.PolicyDisableAntiSpyware), DisableAntiVirus=$($State.PolicyDisableAntiVirus)). By hand: set 'Turn off Microsoft Defender Antivirus' to Not configured in gpedit.msc, or delete those values, then reboot."
    }
    if ($State.PolicyDisableRealtimeMonitoring -eq 1) {
        $why += "Policy turns real-time protection off (HKLM\SOFTWARE\Policies\Microsoft\Windows Defender\Real-Time Protection: DisableRealtimeMonitoring=1). By hand: set 'Turn off real-time protection' to Not configured in gpedit.msc, or delete that value, then reboot."
    }
    if ($State.ServiceStartType -eq "Disabled" -or $State.ServiceRegistryStart -eq 4) {
        $why += "The WinDefend service is disabled (StartType=$($State.ServiceStartType), registry Start=$($State.ServiceRegistryStart)). Windows does not let an admin shell change this protected service. By hand: undo the tool or setting that disabled it (Start=2 is the normal value), then reboot."
    }
    if ($State.AMRunningMode -match "Passive") {
        $why += "Defender is in passive mode, which usually means another antivirus is registered. By hand: uninstall or turn off that product so Defender becomes active."
    }
    return $why
}

$toggleLog = Join-Path $ResultsDir "defender-toggle.txt"
function Write-ToggleLog([string] $Line) {
    Add-Content -Path $toggleLog -Value "$(Get-Date -Format o)  $Line" -Encoding utf8
    Write-Host "== $Line" -ForegroundColor Magenta
}
function Write-ToggleState([string] $Title, $State) {
    Add-Content -Path $toggleLog -Value "$(Get-Date -Format o)  $Title" -Encoding utf8
    Add-Content -Path $toggleLog -Value (($State | Format-List | Out-String).TrimEnd()) -Encoding utf8
}
function Wait-Defender([scriptblock] $Condition, [int] $Seconds) {
    for ($i = 0; $i -lt $Seconds; $i++) {
        $st = Get-DefenderState
        if (& $Condition $st) { return $st }
        Start-Sleep -Seconds 1
    }
    return (Get-DefenderState)
}

# ---------------------------------------------------------------- Pass 1 (Defender as it is)
$runAConsole = Join-Path $ResultsDir "run-A-console.txt"
if (-not $defenderActive) {
    if ($ToggleDefender -and (Test-Path $runAConsole)) {
        Write-Host "== run-A-console.txt already exists; keeping the Defender-off Run A from the earlier pass." -ForegroundColor Cyan
    } else {
        Invoke-Run "A"
    }
    if (-not $ToggleDefender) {
        Write-RunBSkipped $defenderReason
        Write-Host "== Results saved in $ResultsDir" -ForegroundColor Green
        Get-ChildItem $ResultsDir | Format-Table Name, Length
        return
    }
}

# ---------------------------------------------------------------- Pass 2 (Defender scanning)
if ($defenderActive) {
    Invoke-DefenderOnRuns
} else {
    # -ToggleDefender: turn real-time protection on, run A2 and B, then restore the starting state.
    $start = Get-DefenderState
    Write-ToggleLog "-ToggleDefender: starting state recorded"
    Write-ToggleState "Starting state" $start
    $blockers = @(Get-DefenderBlockers $start)
    if ($blockers.Count -gt 0) {
        foreach ($b in $blockers) { Write-ToggleLog "Cannot turn Defender on: $b" }
        Write-ToggleLog "Nothing was changed."
        Write-RunBSkipped "Defender could not be turned on by -ToggleDefender; see defender-toggle.txt."
    } else {
        $startedService = $false
        $changedRtp = $false
        try {
            if ($start.ServiceStatus -ne "Running") {
                Write-ToggleLog "Change: Start-Service WinDefend (was $($start.ServiceStatus))"
                Start-Service WinDefend                                 # [ELEVATED]
                $startedService = $true
            }
            $st = Wait-Defender { param($x) $x.AMRunningMode -eq "Normal" } 60
            if ($st.AMRunningMode -ne "Normal") {
                throw "Defender did not reach AMRunningMode=Normal (now $($st.AMRunningMode))."
            }
            if (-not $st.RealTimeProtectionEnabled) {
                Write-ToggleLog "Change: Set-MpPreference -DisableRealtimeMonitoring `$false"
                Set-MpPreference -DisableRealtimeMonitoring $false          # [ELEVATED]
                $changedRtp = $true
                $st = Wait-Defender { param($x) $x.RealTimeProtectionEnabled -eq $true } 30
            }
            Write-ToggleState "State before A2/B" $st
            if (-not (Test-DefenderScanning $st)) {
                $tp = if ($st.IsTamperProtected) { " Tamper Protection is on and can block Set-MpPreference; by hand: turn Real-time protection on in Windows Security > Virus & threat protection > Manage settings, then rerun." } else { "" }
                throw "Real-time protection did not turn on (RealTimeProtectionEnabled=$($st.RealTimeProtectionEnabled)).$tp"
            }
            Invoke-DefenderOnRuns
        } catch {
            Write-ToggleLog "Stopped: $($_.Exception.Message)"
            if (-not (Test-Path (Join-Path $ResultsDir "run-B-console.txt"))) {
                Write-RunBSkipped "Defender-on pass stopped: $($_.Exception.Message)"
            }
        } finally {
            if ($changedRtp) {
                Write-ToggleLog "Restore: Set-MpPreference -DisableRealtimeMonitoring `$true"
                try { Set-MpPreference -DisableRealtimeMonitoring $true }    # [ELEVATED]
                catch { Write-ToggleLog "Restore FAILED: $($_.Exception.Message). By hand: turn Real-time protection off in Windows Security." }
            }
            if ($startedService) {
                Write-ToggleLog "Restore: Stop-Service WinDefend"
                try { Stop-Service WinDefend -Force -ErrorAction Stop }      # [ELEVATED]
                catch { Write-ToggleLog "Restore FAILED: $($_.Exception.Message). Windows may not let an admin shell stop WinDefend; it was stopped before this run." }
            }
            Start-Sleep -Seconds 3
            $end = Get-DefenderState
            Write-ToggleState "End state" $end
            $same = ($end.ServiceStatus -eq $start.ServiceStatus) -and ($end.RealTimeProtectionEnabled -eq $start.RealTimeProtectionEnabled)
            Write-ToggleLog "Starting state restored (service status and real-time protection): $same"
            if (-not $same) { Write-Warning "Defender did not return to its starting state; see $toggleLog." }
        }
    }
}

Write-Host ""
Write-Host "== Results saved in $ResultsDir" -ForegroundColor Green
Get-ChildItem $ResultsDir | Format-Table Name, Length
