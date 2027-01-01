#Requires -Version 7
<#
.SYNOPSIS
    Two-way sync benchmarks: detect, and the cases full-upload, edit-1pct, small-1000 and bidir, or
    those four together with -Case upload-all.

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

    full-upload   -Files files of 16 KiB plus one -LargeFileMb file, sent to an empty prefix:
                  hydrant sync --once against rclone copy.
    edit-1pct     1% of those files are edited, then every tool runs again.
    small-1000    1,000 new 4 KiB files, the per-file overhead case.
    bidir         After a first sync, files change locally, remotely and on both sides at once.
                  hydrant sync and rclone bisync each sync their own prefix. Every edit must be on both
                  sides afterwards, or the script counts it as lost; a lost Hydrant edit fails the run.

    The upload cases need an S3 bucket the script may write to. Pass -S3Endpoint, -Bucket and
    -Region, and set AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY. Hydrant sends -RcloneTransfers files
    at once, and rclone runs twice: with that many transfers and checkers, and with its own defaults
    (4 transfers, 8 checkers). Each case runs -Runs times, the tools take turns going first, and the
    table shows medians. Each run writes under a new prefix hydrant-bench-<time>/ and removes it
    at the end unless -KeepRemote is given.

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
    [int]    $RcloneTransfers = 32,
    [int]    $Runs = 3,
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
# Chocolatey puts a launcher on PATH. Run rclone itself, or its time and memory are the launcher's.
if ($Rclone -like "*\chocolatey\bin\*") {
    $Rclone = (Get-ChildItem (Join-Path (Split-Path (Split-Path $Rclone)) "lib") -Recurse -Filter rclone.exe | Select-Object -First 1).FullName
}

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

# ------------------------------------------------------------------ upload cases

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
# Output goes through a pipe: Start-Process opens its log file write-through, which adds a disk flush per printed line.
function Measure-Run([string] $exe, [string[]] $argList, [string] $log) {
    $start = [Diagnostics.ProcessStartInfo]::new($exe, ($argList -join ' '))
    $start.UseShellExecute = $false; $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = [Diagnostics.Process]::Start($start)
    $out = $p.StandardOutput.ReadToEndAsync(); $err = $p.StandardError.ReadToEndAsync()
    $peak = 0L
    while (-not $p.HasExited) {
        try { $p.Refresh(); if ($p.PeakWorkingSet64 -gt $peak) { $peak = $p.PeakWorkingSet64 } } catch { }
        Start-Sleep -Milliseconds 5
    }
    $p.WaitForExit()
    $sw.Stop()
    [IO.File]::WriteAllText($log, $out.Result); [IO.File]::WriteAllText("$log.err", $err.Result)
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

    if (Test-Path $WorkDir) { Remove-Item $WorkDir -Recurse -Force }
    New-Item -ItemType Directory -Force $WorkDir | Out-Null
    # An empty config file of our own, so rclone stops warning on every call that it has none.
    $env:RCLONE_CONFIG = Join-Path $WorkDir "rclone.conf"
    New-Item -ItemType File -Force $env:RCLONE_CONFIG | Out-Null

    $parallel = $RcloneTransfers
    $tools = [ordered]@{
        "Hydrant, $parallel files"     = $null
        "rclone, $parallel transfers"  = @("--transfers", "$parallel", "--checkers", "$parallel")
        "rclone, defaults"      = @()
    }
    # The quickest way rclone documents for S3: trust the listing's time instead of asking for each object's own.
    $fastEdit = "rclone, $parallel transfers, --update --use-server-modtime"
    $samples = [Collections.Generic.List[object]]::new()
    $script:order = 0

    function Invoke-HydrantSync([string] $dir, [string] $prefix, [string] $journal, [string] $log) {
        Measure-Run $HydrantExe @("sync", $dir, $S3Endpoint, $Bucket, "--prefix", "$prefix/", "--region", $Region, "--journal", $journal,
            "--once", "--device", "bench", "--parallel-files", "$parallel") $log
    }

    # Runs one case with every tool. The tool that goes first changes each time, so none always finds a warm server.
    function Measure-Case([string] $name, [Collections.IDictionary] $with, [scriptblock] $run) {
        $keys = @($with.Keys)
        for ($i = 0; $i -lt $keys.Count; $i++) {
            $k = ($i + $script:order) % $keys.Count
            $m = & $run $keys[$k] $with[$keys[$k]] "t$k"
            if ($m.Exit -ne 0) { throw "$name with $($keys[$k]) exited with $($m.Exit); see the logs in $WorkDir" }
            $lost = @(if ($m.PSObject.Properties["Lost"]) { $m.Lost })
            $samples.Add([pscustomobject]@{ case = $name; tool = $keys[$k]; seconds = $m.Seconds; peak_mb = $m.PeakMb; lost = $lost })
            Write-Host ("{0,-12} {1,-50} {2,8:F3}s {3,7:F1} MB" -f $name, $keys[$k], $m.Seconds, $m.PeakMb)
        }
        $script:order++
    }
    # Every file must be in the bucket with the right size, or the time means nothing.
    function Assert-Uploaded([string] $dir, [string] $prefix) {
        & $Rclone check $dir "hbench:$Bucket/$prefix" --size-only --checkers 32 2> (Join-Path $WorkDir "check.log")
        if ($LASTEXITCODE -ne 0) { throw "$prefix does not match $dir; see check.log" }
    }

    for ($run = 1; $run -le $Runs; $run++) {
        $pfx = "hydrant-bench-" + (Get-Date -Format "yyyyMMdd-HHmmss")
        $w = Join-Path $WorkDir "run$run"
        New-Item -ItemType Directory -Force $w | Out-Null
        Write-Step "Run $run of $Runs"
        $copy = {
            param($tool, $flags, $id)
            $log = Join-Path $w "$name-$id.log"
            $m = if ($null -eq $flags) { Invoke-HydrantSync $src "$pfx/$set-$id" (Join-Path $w "journal-$set-$id") $log }
                 else { Measure-Run $Rclone (@("copy", $src, "hbench:$Bucket/$pfx/$set-$id") + $flags) $log }
            Assert-Uploaded $src "$pfx/$set-$id"
            $m
        }
        try {
            if ($Case -in @("full-upload", "edit-1pct", "upload-all")) {
                $src = Join-Path $w "data"; $set = "full"; $name = "full-upload"
                New-Files $src $Files 16KB ($Seed + $run)
                New-LargeFile (Join-Path $src "large.bin") $LargeFileMb ($Seed + $run)
                Measure-Case $name $tools $copy
                if ($Case -ne "full-upload") {
                    # edit-1pct has one more rclone row, which needs a copy of its own to start from.
                    $with = [ordered]@{}
                    foreach ($k in $tools.Keys) { $with[$k] = $tools[$k] }
                    $with[$fastEdit] = $tools["rclone, $parallel transfers"] + @("--update", "--use-server-modtime")
                    & $Rclone copy $src "hbench:$Bucket/$pfx/full-t3" --transfers 32 2>$null
                    $rng = [Random]::new($Seed + $run)
                    Get-ChildItem -LiteralPath $src -Recurse -File -Filter "f*.bin" | Sort-Object { $rng.Next() } |
                        Select-Object -First ([Math]::Max(1, [int]($Files / 100))) | ForEach-Object { [IO.File]::AppendAllText($_.FullName, "edit") }
                    $name = "edit-1pct"
                    Measure-Case $name $with $copy
                }
            }
            if ($Case -in @("small-1000", "upload-all")) {
                $src = Join-Path $w "small"; $set = "small"; $name = "small-1000"
                New-Files $src 1000 4KB ($Seed + 100 + $run)
                Measure-Case $name $tools $copy
            }
            if ($Case -in @("bidir", "upload-all")) {
                Measure-Case "bidir" $tools {
                    param($tool, $flags, $id)
                    $dir = Join-Path $w "bidir-$id"; $there = "$pfx/bidir-$id"; $journal = Join-Path $w "journal-bidir-$id"; $log = Join-Path $w "bidir-$id.log"
                    New-Files $dir 200 8KB ($Seed + 3)
                    $bisync = @("bisync", $dir, "hbench:$Bucket/$there") + $flags
                    $first = if ($null -eq $flags) { Invoke-HydrantSync $dir $there $journal "$log.first" } else { Measure-Run $Rclone ($bisync + "--resync") "$log.first" }
                    if ($first.Exit -ne 0) { throw "The first bidir sync with $tool failed" }

                    # The same edits for every tool: 5 files here, 5 there, 3 on both sides.
                    $names = @(Get-ChildItem -LiteralPath $dir -Recurse -File | ForEach-Object { $_.FullName.Substring($dir.Length + 1).Replace('\', '/') } | Sort-Object)
                    $localOnly = $names[0..4]; $remoteOnly = $names[5..9]; $both = $names[10..12]
                    $remoteText = Join-Path $w "remote-edit.txt"
                    foreach ($n in $localOnly + $both) { [IO.File]::WriteAllText((Join-Path $dir $n), "local edit of $n") }
                    foreach ($n in $remoteOnly + $both) {
                        [IO.File]::WriteAllText($remoteText, "remote edit of $n")
                        & $Rclone copyto $remoteText "hbench:$Bucket/$there/$n" | Out-Null
                    }
                    $m = if ($null -eq $flags) { Invoke-HydrantSync $dir $there $journal $log } else { Measure-Run $Rclone $bisync $log }

                    # Every edit must be on both sides afterwards, whatever the tool named the copies.
                    $back = Join-Path $w "bidir-$id-remote"
                    & $Rclone copy "hbench:$Bucket/$there" $back --transfers 32 2>$null
                    $lost = @(foreach ($side in @($dir, $back)) {
                        $texts = @(Get-ChildItem -LiteralPath $side -Recurse -File | Where-Object Length -lt 1KB | ForEach-Object { [IO.File]::ReadAllText($_.FullName) })
                        foreach ($t in @($localOnly + $both | ForEach-Object { "local edit of $_" }) + @($remoteOnly + $both | ForEach-Object { "remote edit of $_" })) {
                            if ($texts -cnotcontains $t) { "$(Split-Path $side -Leaf): $t" }
                        }
                    })
                    $m | Add-Member -PassThru Lost $lost
                }
            }
        } finally {
            if (-not $KeepRemote) { & $Rclone purge "hbench:$Bucket/$pfx" 2>$null | Out-Null }
            Get-ChildItem -LiteralPath $w -Directory | Remove-Item -Recurse -Force
        }
    }

    function Get-Median([double[]] $v) {
        $v = @($v | Sort-Object); $h = [int][Math]::Floor($v.Count / 2)
        if ($v.Count % 2) { $v[$h] } else { ($v[$h - 1] + $v[$h]) / 2 }
    }
    $summary = foreach ($g in $samples | Group-Object case, tool) {
        $s = @($g.Group.seconds)
        [pscustomobject]@{
            case = $g.Group[0].case; tool = $g.Group[0].tool; runs = $s.Count
            median_s = [Math]::Round((Get-Median $s), 3); min_s = ($s | Measure-Object -Minimum).Minimum; max_s = ($s | Measure-Object -Maximum).Maximum
            peak_mb = ($g.Group.peak_mb | Measure-Object -Maximum).Maximum
            edits_lost = if ($g.Group[0].case -eq "bidir") { @($g.Group | ForEach-Object { $_.lost }).Count } else { $null }
        }
    }
    $rows = @("| Case | Tool | Median (s) | Min to max (s) | Hydrant is | Peak memory (MB) | Edits lost |", "|---|---|---:|---:|---:|---:|---:|")
    foreach ($r in $summary) {
        $h = ($summary | Where-Object { $_.case -eq $r.case -and $_.tool -like "Hydrant*" }).median_s
        $x = if ($r.tool -like "Hydrant*") { "" } else { "{0:F2}x as fast" -f ($r.median_s / $h) }
        $rows += "| {0} | {1} | {2:F2} | {3:F2} to {4:F2} | {5} | {6:F0} | {7} |" -f $r.case, $r.tool, $r.median_s, $r.min_s, $r.max_s, $x, $r.peak_mb, $r.edits_lost
    }
    $rows | Write-Host
    [ordered]@{
        machine = (Get-CimInstance Win32_Processor).Name; windows = [Environment]::OSVersion.VersionString
        rclone = "$((& $Rclone version)[0])"; files = $Files; large_file_mb = $LargeFileMb; runs = $Runs; transfers = $parallel
        table = $rows; summary = $summary; samples = $samples
    } | ConvertTo-Json -Depth 6 | Set-Content $OutFile
    $bad = @($samples | Where-Object { $_.tool -like "Hydrant*" -and $_.lost.Count -gt 0 })
    if ($bad) { Write-Error "Hydrant lost edits: $($bad.lost -join '; ')"; exit 1 }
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
