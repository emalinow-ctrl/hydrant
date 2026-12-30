#Requires -Version 7
<#
.SYNOPSIS
    Two-way sync benchmarks. Phase 2 has one case, detect: how fast Hydrant learns that files changed.

.DESCRIPTION
    detect
      1. Builds a local store of -Files small files and mounts it with --journal.
      2. Edits -Edits files picked at random (seeded), renames one and deletes one.
      3. Times how long until every one of those changes is in the sync journal,
         read with `hydrant journal`. Hydrant learns of them from Cloud Files notices,
         so the time should not grow with -Files.
      4. Times the baseline: a full listing of a plain folder with the same number of
         files, with `rclone lsjson -R` (what rclone bisync must do on each run to find
         changes, before any comparison or transfer).
      5. Unmounts, edits more files while Hydrant is not running, mounts again and times
         how long the USN backstop takes to record them.

    Every number is wall-clock on this machine. Detection is correct only if every expected
    change appears in the journal; the result's all_found column says so.

.EXAMPLE
    .\scripts\bench\sync-matrix.ps1 -HydrantExe .\artifacts\win-x64\hydrant.exe -Case detect -Files 100000

.NOTES
    Needs rclone on PATH:  winget install Rclone.Rclone
    Run from an ordinary PowerShell 7 window on an NTFS drive. The USN step reports
    "backstop off" when the journal cannot be read without administrator rights.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $HydrantExe,
    [ValidateSet("detect")] [string] $Case = "detect",
    [string] $Rclone = "rclone",
    [string] $WorkDir = "C:\HydrantSyncBench",
    [int]    $Files = 100000,
    [int]    $Edits = 10,
    [int]    $Seed = 42,
    [int]    $TimeoutSec = 180,
    [string] $OutFile = "sync-results.json"
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest
$HydrantExe = (Resolve-Path $HydrantExe).Path
$Rclone = (Get-Command $Rclone).Source

function Write-Step($text) { Write-Host "== $text" -ForegroundColor Cyan }

function Stop-Quietly($proc) {
    if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue; $proc.WaitForExit(10000) | Out-Null }
}

function Start-JournaledMount([string] $store, [string] $root, [string] $journal, [string] $log) {
    & $HydrantExe unmount $root *> $null
    $p = Start-Process $HydrantExe -ArgumentList @("mount", $store, $root, "--journal", $journal, "--pipe", "hydrant-sync-bench-$PID") `
        -PassThru -WindowStyle Hidden -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while (-not ((Test-Path $log) -and (Select-String -LiteralPath $log -Pattern "Hydrant connected" -Quiet))) {
        if ($p.HasExited) { throw "hydrant mount exited early; see $log.err" }
        if ($sw.Elapsed.TotalSeconds -gt $TimeoutSec) { throw "Timed out waiting for the mount" }
        Start-Sleep -Milliseconds 50
    }
    return $p
}

function Get-JournalLines([string] $journal) {
    & $HydrantExe journal $journal 2>$null | Where-Object { $_ -notmatch '^#' }
}

# Waits until every expected (kind, path) pair is in the journal. Returns elapsed ms, or -1 on timeout.
function Wait-ForChanges([string] $journal, [object[]] $expected, [Diagnostics.Stopwatch] $sw) {
    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec) {
        $lines = @(Get-JournalLines $journal)
        $missing = @($expected | Where-Object {
            $e = $_
            -not ($lines | Where-Object { $f = $_ -split "`t"; $f[2] -eq $e.Kind -and $f[3] -like "$($e.Path)*" })
        })
        if ($missing.Count -eq 0) { return [Math]::Round($sw.Elapsed.TotalMilliseconds, 1) }
        Start-Sleep -Milliseconds 25
    }
    return -1
}

function Edit-File([string] $path) {
    # Opening for append hydrates the placeholder if needed, then writes and closes it.
    [IO.File]::AppendAllText($path, "edited $(Get-Date -Format o)`n")
}

# ------------------------------------------------------------------ detect

if (Test-Path $WorkDir) { Remove-Item $WorkDir -Recurse -Force }
New-Item -ItemType Directory -Force $WorkDir | Out-Null
$store = Join-Path $WorkDir "store"
$root = Join-Path $WorkDir "root"
$journal = Join-Path $WorkDir "journal"
$plain = Join-Path $WorkDir "plain"
$log = Join-Path $WorkDir "hydrant.log"

Write-Step "Building a store of $Files files"
& $HydrantExe init-store $store --small-files $Files --large-file-mb 1 --torture-files 0 --seed $Seed | Out-Null
if ($LASTEXITCODE -ne 0) { throw "init-store failed" }

Write-Step "Mounting with --journal"
New-Item -ItemType Directory -Force $root | Out-Null
$mount = Start-JournaledMount $store $root $journal $log
$result = [ordered]@{ case = "detect"; files = $Files; edits = $Edits; machine = (Get-CimInstance Win32_Processor).Name; windows = [Environment]::OSVersion.VersionString }
try {
    $all = @(Get-ChildItem -LiteralPath $root -Recurse -File | Select-Object -ExpandProperty FullName)
    $rng = [Random]::new($Seed)
    $picked = @(0..($Edits + 1) | ForEach-Object { $all[$rng.Next($all.Count)] } | Select-Object -Unique)
    if ($picked.Count -lt $Edits + 2) { throw "Not enough distinct files to edit" }
    $rel = { param($p) $p.Substring($root.Length + 1).Replace('\', '/') }

    Write-Step "Editing $Edits files, renaming 1, deleting 1 while mounted"
    $expected = @()
    $sw = [Diagnostics.Stopwatch]::StartNew()
    foreach ($f in $picked[0..($Edits - 1)]) { Edit-File $f; $expected += [pscustomobject]@{ Kind = "Write"; Path = (& $rel $f) } }
    $renameFrom = $picked[$Edits]; $renameTo = "$renameFrom.renamed"
    Move-Item -LiteralPath $renameFrom -Destination $renameTo
    $expected += [pscustomobject]@{ Kind = "Rename"; Path = (& $rel $renameFrom) }
    Remove-Item -LiteralPath $picked[$Edits + 1]
    $expected += [pscustomobject]@{ Kind = "Delete"; Path = (& $rel $picked[$Edits + 1]) }
    $editMs = [Math]::Round($sw.Elapsed.TotalMilliseconds, 1)
    $detectMs = Wait-ForChanges $journal $expected $sw
    $result.edit_ms = $editMs
    $result.detect_ms = $detectMs
    $result.all_found = $detectMs -ge 0
    Write-Host "Hydrant: all $($expected.Count) changes in the journal after $detectMs ms (edits took $editMs ms)"
} finally {
    Stop-Quietly $mount
    & $HydrantExe unmount $root *> $null
}

Write-Step "Baseline: rclone listing $Files files"
New-Item -ItemType Directory -Force $plain | Out-Null
for ($i = 0; $i -lt $Files; $i++) {
    $dir = Join-Path $plain ("d{0:D4}" -f [Math]::Floor($i / 1000))
    if ($i % 1000 -eq 0) { [IO.Directory]::CreateDirectory($dir) | Out-Null }
    [IO.File]::WriteAllBytes((Join-Path $dir "f$i.bin"), [byte[]]@(1))
}
$sw = [Diagnostics.Stopwatch]::StartNew()
& $Rclone lsjson -R --files-only $plain | Out-Null
$result.rclone_list_ms = [Math]::Round($sw.Elapsed.TotalMilliseconds, 1)
$result.rclone_list_files = $i
Write-Host "rclone lsjson -R over $i files: $($result.rclone_list_ms) ms"

Write-Step "Editing $Edits files while Hydrant is not running, then remounting"
# The files edited above are fully local now, so they can be written without the provider running.
$hydrated = @($picked[0..($Edits - 1)])
$offlineExpected = @()
foreach ($f in $hydrated) {
    try { Edit-File $f; $offlineExpected += [pscustomobject]@{ Kind = "Write"; Path = $f.Substring($root.Length + 1).Replace('\', '/') } } catch { }
}
$sw = [Diagnostics.Stopwatch]::StartNew()
$mount = Start-JournaledMount $store $root $journal $log
try {
    $backstopOn = -not (Select-String -LiteralPath $log -Pattern "USN backstop off" -Quiet)
    $result.usn_backstop = $backstopOn
    $result.offline_edits = $offlineExpected.Count
    if ($backstopOn -and $offlineExpected.Count -gt 0) {
        $ms = Wait-ForChanges $journal $offlineExpected $sw
        $result.usn_catchup_ms = $ms
        Write-Host "USN backstop: $($offlineExpected.Count) offline edits recorded $ms ms after remount started"
    } else {
        Write-Host "USN backstop off or no offline edits; see $log"
    }
} finally {
    Stop-Quietly $mount
    & $HydrantExe unmount $root *> $null
}

$result | ConvertTo-Json | Tee-Object -FilePath $OutFile
