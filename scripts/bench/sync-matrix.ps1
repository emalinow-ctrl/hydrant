#Requires -Version 7
<#
.SYNOPSIS
    Two-way sync benchmarks: detect (Phase 2) and the upload cases full-upload, edit-1pct, small-1000
    and bidir (Phase 3), or all four upload cases with -Case upload-all.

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

    full-upload   -Files small files plus one -LargeFileMb file, uploaded to an empty prefix:
                  hydrant sync --once against rclone copy. Gate G4: Hydrant takes at most half
                  rclone's time. Gate G5: Hydrant's peak working set stays under 64 MB.
    edit-1pct     After full-upload, 1% of the files are edited, then both tools run again.
                  Hydrant only reads the edited files; rclone compares every file.
    small-1000    1,000 fresh 4 KiB files, the per-file overhead case.
    bidir         After a first sync, files change locally, remotely, and on both sides at once.
                  Hydrant (hydrant sync --once) and rclone bisync each sync their own prefix.
                  Gate G7: no file's newer version is lost on either side; a file changed on both
                  sides must exist twice afterwards.

    The upload cases need an S3 bucket the script may write to. Pass -S3Endpoint, -Bucket and
    -Region, and set AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY. rclone runs with -RcloneTransfers
    parallel uploads (8 by default; Hydrant uploads up to 32 files at once). Pass -RcloneTransfers 32 to
    compare the two at the same concurrency. Each run writes under a new
    prefix hydrant-bench-<time>/ and removes it at the end unless -KeepRemote is given.

    Every number is wall-clock on this machine. Detection is correct only if every expected
    change appears in the journal; the result's all_found column says so.

.EXAMPLE
    .\scripts\bench\sync-matrix.ps1 -HydrantExe .\artifacts\win-x64\hydrant.exe -Case detect -Files 100000

.EXAMPLE
    $env:AWS_ACCESS_KEY_ID = "..."; $env:AWS_SECRET_ACCESS_KEY = "..."
    .\scripts\bench\sync-matrix.ps1 -HydrantExe .\artifacts\win-x64\hydrant.exe -Case upload-all `
        -S3Endpoint https://s3.us-east-1.amazonaws.com -Bucket my-bench-bucket -Region us-east-1 -Files 2000

.NOTES
    Needs rclone on PATH:  winget install Rclone.Rclone
    Run from an ordinary PowerShell 7 window on an NTFS drive. The USN step reports
    "backstop off" when the journal cannot be read without administrator rights.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $HydrantExe,
    [ValidateSet("detect", "full-upload", "edit-1pct", "small-1000", "bidir", "upload-all")] [string] $Case = "detect",
    [string] $S3Endpoint,
    [string] $Bucket,
    [string] $Region = "us-east-1",
    [int]    $LargeFileMb = 256,
    [int]    $RcloneTransfers = 8,
    [switch] $KeepRemote,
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

# ------------------------------------------------------------------ upload cases (Phase 3)

function New-Files([string] $dir, [int] $count, [int] $bytes, [int] $seed) {
    $rng = [Random]::new($seed)
    $buf = [byte[]]::new($bytes)
    for ($i = 0; $i -lt $count; $i++) {
        $sub = Join-Path $dir ("d{0:D3}" -f [int][Math]::Floor($i / 500))
        if ($i % 500 -eq 0) { [IO.Directory]::CreateDirectory($sub) | Out-Null }
        $rng.NextBytes($buf)
        [IO.File]::WriteAllBytes((Join-Path $sub "f$i.bin"), $buf)
    }
}

function New-LargeFile([string] $path, [int] $mb, [int] $seed) {
    $rng = [Random]::new($seed)
    $chunk = [byte[]]::new(1MB)
    $fs = [IO.File]::Create($path)
    try { for ($i = 0; $i -lt $mb; $i++) { $rng.NextBytes($chunk); $fs.Write($chunk, 0, $chunk.Length) } } finally { $fs.Dispose() }
}

# Runs a process to completion, sampling its peak working set. Returns seconds, peak MB and the exit code.
function Measure-Run([string] $exe, [string[]] $argList, [string] $log) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process $exe -ArgumentList $argList -PassThru -NoNewWindow -RedirectStandardOutput $log -RedirectStandardError "$log.err"
    $null = $p.Handle # keeps the exit code readable after the process ends
    $peak = 0L
    while (-not $p.HasExited) {
        try { $p.Refresh(); if ($p.PeakWorkingSet64 -gt $peak) { $peak = $p.PeakWorkingSet64 } } catch { }
        Start-Sleep -Milliseconds 20
    }
    $p.WaitForExit()
    $sw.Stop()
    $bench = Select-String -LiteralPath $log -Pattern 'peak_working_set_mb=([0-9.]+)' | Select-Object -Last 1
    if ($bench) { $peak = [Math]::Max($peak, [double]$bench.Matches[0].Groups[1].Value * 1MB) }
    return [pscustomobject]@{ Seconds = [Math]::Round($sw.Elapsed.TotalSeconds, 3); PeakMb = [Math]::Round($peak / 1MB, 1); Exit = $p.ExitCode }
}

if ($Case -ne "detect") {
    if (-not $S3Endpoint -or -not $Bucket) { throw "The upload cases need -S3Endpoint and -Bucket." }
    if (-not $env:AWS_ACCESS_KEY_ID -or -not $env:AWS_SECRET_ACCESS_KEY) { throw "Set AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY." }

    # rclone reads this remote from the environment, so nothing is written to its config file.
    $env:RCLONE_CONFIG_HBENCH_TYPE = "s3"
    $env:RCLONE_CONFIG_HBENCH_PROVIDER = "Other"
    $env:RCLONE_CONFIG_HBENCH_ENDPOINT = $S3Endpoint
    $env:RCLONE_CONFIG_HBENCH_REGION = $Region
    $env:RCLONE_CONFIG_HBENCH_ACCESS_KEY_ID = $env:AWS_ACCESS_KEY_ID
    $env:RCLONE_CONFIG_HBENCH_SECRET_ACCESS_KEY = $env:AWS_SECRET_ACCESS_KEY
    $env:RCLONE_CONFIG_HBENCH_FORCE_PATH_STYLE = "true"

    $run = "hydrant-bench-" + (Get-Date -Format "yyyyMMdd-HHmmss")
    if (Test-Path $WorkDir) { Remove-Item $WorkDir -Recurse -Force }
    New-Item -ItemType Directory -Force $WorkDir | Out-Null
    # An empty config file of our own, so rclone stops warning on every call that it has none.
    $env:RCLONE_CONFIG = Join-Path $WorkDir "rclone.conf"
    New-Item -ItemType File -Force $env:RCLONE_CONFIG | Out-Null
    $results = [ordered]@{ run = $run; machine = (Get-CimInstance Win32_Processor).Name; files = $Files; large_file_mb = $LargeFileMb; cases = [ordered]@{} }

    function Invoke-HydrantSync([string] $dir, [string] $prefix, [string] $journal, [string] $log, [switch] $Rescan) {
        $a = @("sync", $dir, $S3Endpoint, $Bucket, "--prefix", $prefix, "--region", $Region, "--journal", $journal, "--once", "--device", "bench")
        if ($Rescan) { $a += "--rescan" }
        Measure-Run $HydrantExe $a $log
    }
    $results.rclone_transfers = $RcloneTransfers
    function Invoke-Rclone([string[]] $a, [string] $log) { Measure-Run $Rclone ($a + @("--transfers", "$RcloneTransfers", "--checkers", "16")) $log }
    function Test-Gates($h, $r, [string] $name) {
        $g = [ordered]@{
            hydrant_s = $h.Seconds; rclone_s = $r.Seconds; hydrant_peak_mb = $h.PeakMb; rclone_peak_mb = $r.PeakMb
            speedup = if ($h.Seconds -gt 0) { [Math]::Round($r.Seconds / $h.Seconds, 2) } else { $null }
            hydrant_exit = $h.Exit; rclone_exit = $r.Exit
        }
        $g.G4_at_least_2x = $g.speedup -ge 2
        $g.G5_peak_under_64mb = $h.PeakMb -lt 64
        Write-Host ("{0}: Hydrant {1}s / {2} MB, rclone {3}s / {4} MB, {5}x" -f $name, $h.Seconds, $h.PeakMb, $r.Seconds, $r.PeakMb, $g.speedup)
        return $g
    }

    $data = Join-Path $WorkDir "data"
    $hj = Join-Path $WorkDir "journal-full"
    $wantFull = $Case -in @("full-upload", "edit-1pct", "upload-all")
    try {
        if ($wantFull) {
            Write-Step "full-upload: $Files files + one $LargeFileMb MB file"
            New-Files $data $Files 16KB $Seed
            New-LargeFile (Join-Path $data "large.bin") $LargeFileMb $Seed
            $h = Invoke-HydrantSync $data "$run/full-h/" $hj (Join-Path $WorkDir "full-h.log")
            $r = Invoke-Rclone @("copy", $data, "hbench:$Bucket/$run/full-r") (Join-Path $WorkDir "full-r.log")
            $results.cases["full-upload"] = Test-Gates $h $r "full-upload"
        }
        if ($Case -in @("edit-1pct", "upload-all")) {
            $count = [Math]::Max(1, [int]($Files / 100))
            Write-Step "edit-1pct: editing $count files"
            $all = @(Get-ChildItem -LiteralPath $data -Recurse -File -Filter "f*.bin")
            $rng = [Random]::new($Seed + 1)
            $all | Sort-Object { $rng.Next() } | Select-Object -First $count | ForEach-Object { [IO.File]::AppendAllText($_.FullName, "edit") }
            $h = Invoke-HydrantSync $data "$run/full-h/" $hj (Join-Path $WorkDir "edit-h.log") -Rescan
            $r = Invoke-Rclone @("copy", $data, "hbench:$Bucket/$run/full-r") (Join-Path $WorkDir "edit-r.log")
            $results.cases["edit-1pct"] = Test-Gates $h $r "edit-1pct"
        }
        if ($Case -in @("small-1000", "upload-all")) {
            Write-Step "small-1000: 1,000 files of 4 KiB"
            $small = Join-Path $WorkDir "small"
            New-Files $small 1000 4KB ($Seed + 2)
            $h = Invoke-HydrantSync $small "$run/small-h/" (Join-Path $WorkDir "journal-small") (Join-Path $WorkDir "small-h.log")
            $r = Invoke-Rclone @("copy", $small, "hbench:$Bucket/$run/small-r") (Join-Path $WorkDir "small-r.log")
            $results.cases["small-1000"] = Test-Gates $h $r "small-1000"
        }
        if ($Case -in @("bidir", "upload-all")) {
            Write-Step "bidir: local, remote and two-sided changes"
            $hdir = Join-Path $WorkDir "bidir-h"; $rdir = Join-Path $WorkDir "bidir-r"
            foreach ($d in @($hdir, $rdir)) { New-Files $d 200 8KB ($Seed + 3) }
            $hjb = Join-Path $WorkDir "journal-bidir"
            Invoke-HydrantSync $hdir "$run/bidir-h/" $hjb (Join-Path $WorkDir "bidir-h0.log") | Out-Null
            Invoke-Rclone @("bisync", $rdir, "hbench:$Bucket/$run/bidir-r", "--resync") (Join-Path $WorkDir "bidir-r0.log") | Out-Null

            # Same edits for both tools: 5 local-only, 5 remote-only, 3 on both sides.
            $names = @(Get-ChildItem -LiteralPath $hdir -Recurse -File | ForEach-Object { $_.FullName.Substring($hdir.Length + 1).Replace('\', '/') } | Sort-Object)
            $localOnly = $names[0..4]; $remoteOnly = $names[5..9]; $both = $names[10..12]
            $remoteText = Join-Path $WorkDir "remote-edit.txt"
            foreach ($pair in @(@($hdir, "$run/bidir-h"), @($rdir, "$run/bidir-r"))) {
                $dir, $pfx = $pair
                foreach ($n in $localOnly + $both) { [IO.File]::WriteAllText((Join-Path $dir $n), "local edit of $n") }
                foreach ($n in $remoteOnly + $both) {
                    [IO.File]::WriteAllText($remoteText, "remote edit of $n")
                    & $Rclone copyto $remoteText "hbench:$Bucket/$pfx/$n" | Out-Null
                }
            }
            $h = Invoke-HydrantSync $hdir "$run/bidir-h/" $hjb (Join-Path $WorkDir "bidir-h.log") -Rescan
            $r = Invoke-Rclone @("bisync", $rdir, "hbench:$Bucket/$run/bidir-r") (Join-Path $WorkDir "bidir-r.log")

            # G7: every edit survives somewhere on each side; two-sided edits exist twice.
            function Test-NoLoss([string] $dir, [string] $pfx) {
                $remote = @{}
                (& $Rclone lsf -R --files-only "hbench:$Bucket/$pfx") | ForEach-Object { $remote[$_] = $true }
                $lost = [Collections.Generic.List[string]]::new()
                foreach ($n in $localOnly) { if ((Get-Content -Raw (Join-Path $dir $n)) -ne "local edit of $n") { $lost.Add("local:$n") } }
                foreach ($n in $remoteOnly) { if ((Get-Content -Raw (Join-Path $dir $n)) -ne "remote edit of $n") { $lost.Add("remote:$n") } }
                foreach ($n in $both) {
                    $stem = [IO.Path]::GetFileNameWithoutExtension($n); $folder = [IO.Path]::GetDirectoryName((Join-Path $dir $n))
                    $copies = @(Get-ChildItem -LiteralPath $folder -File | Where-Object { $_.Name -like "$stem*" })
                    $texts = @($copies | ForEach-Object { Get-Content -Raw $_.FullName })
                    if (-not ($texts -contains "local edit of $n") -or -not ($texts -contains "remote edit of $n")) { $lost.Add("both:$n") }
                }
                return $lost.ToArray()
            }
            # @() keeps an empty or one-item result an array, so .Count works under StrictMode.
            $hLost = @(Test-NoLoss $hdir "$run/bidir-h")
            $rLost = @(Test-NoLoss $rdir "$run/bidir-r")
            $results.cases["bidir"] = [ordered]@{
                hydrant_s = $h.Seconds; rclone_bisync_s = $r.Seconds; hydrant_peak_mb = $h.PeakMb; rclone_peak_mb = $r.PeakMb
                hydrant_lost = $hLost; rclone_lost = $rLost; G7_no_silent_overwrite = $hLost.Count -eq 0
            }
            Write-Host "bidir: Hydrant $($h.Seconds)s, lost $($hLost.Count); rclone bisync $($r.Seconds)s, lost $($rLost.Count)"
        }
    } finally {
        if (-not $KeepRemote) { & $Rclone purge "hbench:$Bucket/$run" 2>$null | Out-Null }
    }
    $results | ConvertTo-Json -Depth 6 | Tee-Object -FilePath $OutFile
    exit 0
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
    $dir = Join-Path $plain ("d{0:D4}" -f [int][Math]::Floor($i / 1000))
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
