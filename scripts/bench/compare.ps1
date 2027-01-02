#Requires -Version 7
<#
.SYNOPSIS
    Compares Hydrant with other ways of reading a large remote file on Windows.

.DESCRIPTION
    Every tool reads the same file from the same local HTTP server, with the same
    reads in the same order. Each tool starts cold (fresh mount, empty cache), then
    repeats the reads warm. The bytes each tool returns are hashed and checked
    against the source file, so a fast wrong answer can't win.

    Tools:
      hydrant         hydrant mount-http (Cloud Files API placeholders, data kept on disk)
      hydrant-streaming  hydrant mount-http --streaming (nothing kept on disk, the
                      setting the Windows 11 headline numbers use)
      rclone-off      rclone mount, --vfs-cache-mode off (WinFsp)
      rclone-full     rclone mount, --vfs-cache-mode full (WinFsp, sparse cache)
      webdav          Windows' built-in WebDAV drive (net use), opt-in with -IncludeWebDav
      download        download the whole file first with curl.exe, then read it

    Measured for each tool:
      ready_ms        start of the mount command until the file can be opened
      first_read_ms   open the file and read 64 KB from the middle (cold)
      random_cold     N reads of 64 KB at seeded random 4 KB-aligned offsets
      random_warm     the same N reads again
      seq_mbps        read the first -SeqMB MB in 1 MB blocks
      disk_mb         space the tool used on the local disk afterwards
      bytes_ok        whether every byte read matched the source file

.EXAMPLE
    .\scripts\bench\compare.ps1 -HydrantExe .\artifacts\win-x64\hydrant.exe

.NOTES
    Needs rclone and WinFsp on PATH:  winget install Rclone.Rclone WinFsp.WinFsp
    Run from an ordinary (non-admin) PowerShell 7 window on an NTFS drive.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $HydrantExe,
    [string] $Rclone = "rclone",
    [string] $WorkDir = "C:\HydrantBench",
    [int]    $SizeMB = 2048,
    [int]    $Reads = 200,
    [int]    $SeqMB = 256,
    [int]    $Seed = 42,
    [int]    $Port = 18080,
    [string[]] $DriveLetters = @("R", "S"),
    [string[]] $Tools = @("hydrant", "hydrant-streaming", "rclone-off", "rclone-full", "download"),
    [string] $HydrantPolicy = "partial",
    [string[]] $HydrantExtraArgs = @(),
    [switch] $IncludeWebDav,
    [string] $OutFile = "bench-results.json"
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest
if ($IncludeWebDav -and $Tools -notcontains "webdav") { $Tools += "webdav" }

$HydrantExe = (Resolve-Path $HydrantExe).Path
$Rclone = (Get-Command $Rclone).Source
$Kb64 = 65536
$Url = "http://127.0.0.1:$Port"

Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class DiskSize {
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetCompressedFileSizeW(string path, out uint high);
    public static long Allocated(string path) {
        uint high;
        uint low = GetCompressedFileSizeW(path, out high);
        if (low == 0xFFFFFFFF && Marshal.GetLastWin32Error() != 0) return -1;
        return ((long)high << 32) | low;
    }
}
"@

function Write-Step($text) { Write-Host "== $text" -ForegroundColor Cyan }

# ------------------------------------------------------------------ source file

function New-SourceFile {
    $src = Join-Path $WorkDir "src"
    New-Item -ItemType Directory -Force $src | Out-Null
    $path = Join-Path $src "bench.bin"
    $want = [int64]$SizeMB * 1MB
    if ((Test-Path $path) -and (Get-Item $path).Length -eq $want) { return $path }
    Write-Step "Writing a $SizeMB MB source file"
    $rng = [Random]::new($Seed)
    $buf = [byte[]]::new(4MB)
    $fs = [IO.File]::Create($path)
    try {
        for ($done = 0L; $done -lt $want; $done += $buf.Length) {
            $rng.NextBytes($buf)
            $fs.Write($buf, 0, [int][Math]::Min([int64]$buf.Length, $want - $done))
        }
    } finally { $fs.Dispose() }
    return $path
}

function Get-Offsets([int64] $size) {
    $rng = [Random]::new($Seed)
    $slots = [int64](($size - $Kb64) / 4096)
    1..$Reads | ForEach-Object { [int64]($rng.NextInt64($slots)) * 4096 }
}

function Get-ExpectedHash([string] $path, [int64[]] $offsets) {
    $sha = [Security.Cryptography.IncrementalHash]::CreateHash("SHA256")
    $fs = [IO.FileStream]::new($path, "Open", "Read", "Read", 1, [IO.FileOptions]::RandomAccess)
    $buf = [byte[]]::new($Kb64)
    try {
        foreach ($o in @([int64]($fs.Length / 2)) + $offsets) {
            $fs.Position = $o
            $n = 0
            while ($n -lt $Kb64) { $r = $fs.Read($buf, $n, $Kb64 - $n); if ($r -le 0) { break }; $n += $r }
            $sha.AppendData($buf, 0, $n)
        }
    } finally { $fs.Dispose() }
    [Convert]::ToHexString($sha.GetHashAndReset())
}

# ------------------------------------------------------------------ workload

function Read-Block($fs, [int64] $offset, [byte[]] $buf) {
    $fs.Position = $offset
    $n = 0
    while ($n -lt $buf.Length) {
        $r = $fs.Read($buf, $n, $buf.Length - $n)
        if ($r -le 0) { break }
        $n += $r
    }
    return $n
}

function Invoke-Workload([string] $path, [int64[]] $offsets) {
    $buf = [byte[]]::new($Kb64)
    $sha = [Security.Cryptography.IncrementalHash]::CreateHash("SHA256")
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $fs = [IO.FileStream]::new($path, "Open", "Read", "ReadWrite", 1, [IO.FileOptions]::RandomAccess)
    try {
        $n = Read-Block $fs ([int64]($fs.Length / 2)) $buf
        $first = $sw.Elapsed.TotalMilliseconds
        $sha.AppendData($buf, 0, $n)

        $sw.Restart()
        foreach ($o in $offsets) { $n = Read-Block $fs $o $buf; $sha.AppendData($buf, 0, $n) }
        $cold = $sw.Elapsed.TotalMilliseconds

        $sw.Restart()
        foreach ($o in $offsets) { [void](Read-Block $fs $o $buf) }
        $warm = $sw.Elapsed.TotalMilliseconds
    } finally { $fs.Dispose() }

    $seqBuf = [byte[]]::new(1MB)
    $fs = [IO.FileStream]::new($path, "Open", "Read", "ReadWrite", 1, [IO.FileOptions]::SequentialScan)
    try {
        $sw.Restart()
        $total = 0L
        while ($total -lt [int64]$SeqMB * 1MB) {
            $r = $fs.Read($seqBuf, 0, $seqBuf.Length)
            if ($r -le 0) { break }
            $total += $r
        }
        $seq = $sw.Elapsed.TotalSeconds
    } finally { $fs.Dispose() }

    $mb = $Reads * $Kb64 / 1MB
    [pscustomobject]@{
        first_read_ms      = [Math]::Round($first, 1)
        random_cold_ms     = [Math]::Round($cold, 1)
        random_cold_mbps   = [Math]::Round($mb / ($cold / 1000), 1)
        random_warm_ms     = [Math]::Round($warm, 1)
        random_warm_mbps   = [Math]::Round($mb / ($warm / 1000), 1)
        seq_mbps           = [Math]::Round(($total / 1MB) / $seq, 1)
        hash               = [Convert]::ToHexString($sha.GetHashAndReset())
    }
}

function Wait-ForFile([string] $path, [Diagnostics.Stopwatch] $sw, [int] $timeoutSec = 60) {
    while (-not (Test-Path -LiteralPath $path)) {
        if ($sw.Elapsed.TotalSeconds -gt $timeoutSec) { throw "Timed out waiting for $path" }
        Start-Sleep -Milliseconds 20
    }
    return [Math]::Round($sw.Elapsed.TotalMilliseconds, 0)
}

function Get-FolderAllocatedMB([string] $dir) {
    if (-not (Test-Path $dir)) { return 0 }
    $sum = 0L
    Get-ChildItem -LiteralPath $dir -Recurse -File -Force -ErrorAction SilentlyContinue |
        ForEach-Object { $a = [DiskSize]::Allocated($_.FullName); if ($a -gt 0) { $sum += $a } }
    [Math]::Round($sum / 1MB, 2)
}

function Stop-Quietly($proc) {
    if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue; $proc.WaitForExit(10000) | Out-Null }
}

# ------------------------------------------------------------------ tools

function Test-Hydrant([int64[]] $offsets, [string] $name = "hydrant", [string[]] $modeArgs = @()) {
    $root = Join-Path $WorkDir $name
    $pipe = "$name-bench-$PID"
    & $HydrantExe unmount $root *> $null
    if (Test-Path $root) { Remove-Item $root -Recurse -Force }
    New-Item -ItemType Directory -Force $root | Out-Null
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $unsafeArgs = if ($HydrantPolicy -in @("partial", "progressive")) { @("--unsafe-on-demand") } else { @() }
    $hydrantArgs = @("mount-http", "$Url/bench.bin", $root, "--policy", $HydrantPolicy, "--hydrate-mode", "range", "--trace-timing", "--pipe", $pipe) + $unsafeArgs + $modeArgs + $HydrantExtraArgs
    $p = Start-Process $HydrantExe -ArgumentList $hydrantArgs `
        -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $WorkDir "$name.log") -RedirectStandardError (Join-Path $WorkDir "$name.err")
    try {
        $file = Join-Path $root "bench.bin"
        $ready = Wait-ForFile $file $sw
        $r = Invoke-Workload $file $offsets
        $timingJson = (& $HydrantExe ctl timing --pipe $pipe 2>$null) -join "`n"
        $timing = if ($timingJson -and $timingJson.Trim().StartsWith('{')) { $timingJson | ConvertFrom-Json } else { $null }
        $status = & $HydrantExe status $file --ranges
        $status | Where-Object { $_ -match '^OnDiskRanges:|^\s+\[' } | Select-Object -First 4 | ForEach-Object { Write-Host "$name $_" }
        $line = $status | Where-Object { $_ -match '^OnDiskData:\s+([\d,]+)' } | Select-Object -First 1
        $disk = if ($line) { [Math]::Round([int64](($line -replace '^OnDiskData:\s+', '') -replace '[^\d]', '') / 1MB, 2) } else { -1 }
        $r | Add-Member ready_ms $ready -PassThru | Add-Member disk_mb $disk -PassThru | Add-Member timing $timing -PassThru
    } finally {
        Stop-Quietly $p
        & $HydrantExe unmount $root *> $null
    }
}

function Test-RcloneMount([string] $mode, [string] $letter, [int64[]] $offsets) {
    $cache = Join-Path $WorkDir "rclone-cache-$mode"
    if (Test-Path $cache) { Remove-Item $cache -Recurse -Force }
    $drive = "$($letter):"
    if (Test-Path "$drive\") { throw "Drive $drive is already in use. Pick others with -DriveLetters." }
    $rcAddr = "127.0.0.1:$($Port + 10)"
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process $Rclone -ArgumentList @("mount", ":http:", $drive, "--http-url", $Url, "--read-only",
            "--vfs-cache-mode", $mode, "--cache-dir", $cache, "--dir-cache-time", "1h", "--no-console",
            "--rc", "--rc-addr", $rcAddr, "--rc-no-auth") `
        -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $WorkDir "rclone-$mode.log") -RedirectStandardError (Join-Path $WorkDir "rclone-$mode.err")
    try {
        $file = "$drive\bench.bin"
        $ready = Wait-ForFile $file $sw
        if ($p.HasExited) { throw "rclone mount exited early; see rclone-$mode.err" }
        $r = Invoke-Workload $file $offsets
        $r | Add-Member ready_ms $ready -PassThru | Add-Member disk_mb (Get-FolderAllocatedMB $cache) -PassThru
    } finally {
        # Ask rclone to quit so WinFsp removes the drive cleanly, then make sure it's gone.
        & $Rclone rc core/quit --url "http://$rcAddr/" *> $null
        if (-not $p.WaitForExit(15000)) { Stop-Quietly $p }
        $deadline = (Get-Date).AddSeconds(20)
        while ((Test-Path "$drive\") -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    }
}

function Test-WebDav([int64[]] $offsets, [int64] $size) {
    $limit = (Get-ItemProperty "HKLM:\SYSTEM\CurrentControlSet\Services\WebClient\Parameters" -ErrorAction SilentlyContinue).FileSizeLimitInBytes
    if ($null -eq $limit -or [int64]$limit -lt $size) {
        Write-Warning "Skipping webdav: the WebClient service only allows files up to $limit bytes. See BENCHMARKS.md to raise it."
        return $null
    }
    $dav = Start-Process $Rclone -ArgumentList @("serve", "webdav", (Join-Path $WorkDir "src"), "--addr", "127.0.0.1:$($Port + 1)", "--read-only") -PassThru -WindowStyle Hidden
    try {
        Start-Sleep -Seconds 1
        $drive = "W:"
        net use $drive /delete /y *> $null
        $sw = [Diagnostics.Stopwatch]::StartNew()
        net use $drive "http://127.0.0.1:$($Port + 1)/" | Out-Null
        $file = "$drive\bench.bin"
        $ready = Wait-ForFile $file $sw
        $r = Invoke-Workload $file $offsets
        # The WebClient service keeps its cache where this script can't measure it.
        $r | Add-Member ready_ms $ready -PassThru | Add-Member disk_mb $null -PassThru
    } finally {
        net use W: /delete /y *> $null
        Stop-Quietly $dav
    }
}

function Test-Download([int64[]] $offsets) {
    $dest = Join-Path $WorkDir "download\bench.bin"
    New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
    if (Test-Path $dest) { Remove-Item $dest -Force }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    & curl.exe -s -o $dest "$Url/bench.bin"
    if ($LASTEXITCODE -ne 0) { throw "curl failed with exit code $LASTEXITCODE" }
    $ready = [Math]::Round($sw.Elapsed.TotalMilliseconds, 0)
    $r = Invoke-Workload $dest $offsets
    $r | Add-Member ready_ms $ready -PassThru | Add-Member disk_mb ([Math]::Round([DiskSize]::Allocated($dest) / 1MB, 2)) -PassThru
}

# ------------------------------------------------------------------ run

New-Item -ItemType Directory -Force $WorkDir | Out-Null
$source = New-SourceFile
$size = (Get-Item $source).Length
$offsets = [int64[]](Get-Offsets $size)
$expected = Get-ExpectedHash $source $offsets

# Run the timed workload once on the local source file before any tool is measured. The first
# call of each PowerShell function and .NET method in Invoke-Workload costs several milliseconds,
# and without this it all landed on whichever tool ran first (Hydrant), as "first 64 KB" time.
[void](Invoke-Workload $source $offsets[0..9])

Write-Step "Serving $source at $Url"
$server = Start-Process $Rclone -ArgumentList @("serve", "http", (Split-Path $source), "--addr", "127.0.0.1:$Port", "--read-only") `
    -PassThru -WindowStyle Hidden -RedirectStandardError (Join-Path $WorkDir "server.err")
$results = [ordered]@{}
try {
    $deadline = (Get-Date).AddSeconds(15)
    while ($true) {
        try { Invoke-WebRequest "$Url/bench.bin" -Method Head -TimeoutSec 2 | Out-Null; break }
        catch { if ((Get-Date) -gt $deadline) { throw "The HTTP server did not start." }; Start-Sleep -Milliseconds 200 }
    }

    foreach ($tool in $Tools) {
        Write-Step "Running $tool"
        $r = switch ($tool) {
            "hydrant"     { Test-Hydrant $offsets }
            "hydrant-streaming" { Test-Hydrant $offsets "hydrant-streaming" @("--streaming") }
            "rclone-off"  { Test-RcloneMount "off" $DriveLetters[0] $offsets }
            "rclone-full" { Test-RcloneMount "full" $DriveLetters[1] $offsets }
            "webdav"      { Test-WebDav $offsets $size }
            "download"    { Test-Download $offsets }
            default       { throw "Unknown tool '$tool'" }
        }
        if ($null -eq $r) { continue }
        $r | Add-Member bytes_ok ($r.hash -eq $expected)
        $r.PSObject.Properties.Remove("hash")
        $results[$tool] = $r
        $r | Format-List | Out-String | Write-Host
    }
} finally {
    Stop-Quietly $server
}

$os = Get-CimInstance Win32_OperatingSystem
$cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1).Name
$report = [ordered]@{
    machine   = [ordered]@{ os = "$($os.Caption) $($os.Version)"; cpu = $cpu.Trim(); ram_gb = [Math]::Round($os.TotalVisibleMemorySize / 1MB, 1) }
    versions  = [ordered]@{ hydrant = ((& $HydrantExe 2>$null | Select-Object -First 1) -as [string]).Trim(); rclone = ((& $Rclone version | Select-Object -First 1) -as [string]).Trim() }
    workload  = [ordered]@{ size_mb = $SizeMB; reads = $Reads; read_kb = 64; seq_mb = $SeqMB; seed = $Seed }
    results   = $results
    timestamp = (Get-Date).ToUniversalTime().ToString("o")
}
$report | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 $OutFile

Write-Host ""
Write-Host "| Tool | Ready (ms) | First 64 KB (ms) | Random cold (MB/s) | Random warm (MB/s) | Sequential (MB/s) | Disk used (MB) | Bytes match |"
Write-Host "|---|---:|---:|---:|---:|---:|---:|---|"
foreach ($k in $results.Keys) {
    $r = $results[$k]
    Write-Host ("| {0} | {1} | {2} | {3} | {4} | {5} | {6} | {7} |" -f $k, $r.ready_ms, $r.first_read_ms,
        $r.random_cold_mbps, $r.random_warm_mbps, $r.seq_mbps, $(if ($null -eq $r.disk_mb) { "n/a" } else { $r.disk_mb }), $(if ($r.bytes_ok) { "yes" } else { "NO" }))
}
Write-Host ""
foreach ($name in @("hydrant", "hydrant-streaming")) {
    if (-not $results.Contains($name) -or $null -eq $results[$name].timing -or -not $results[$name].timing.enabled) { continue }
    $t = $results[$name].timing
    Write-Host ("Per-hop breakdown for {0} ({1} chunks, {2:N1} B/chunk alloc, {3:F3} ms/MB CPU):" -f $name, $t.sampleCount, $t.allocBytesPerRead, $t.cpuMsPerMb)
    Write-Host "| Hop | P50 (ms) | P99 (ms) | Mean (ms) |"
    Write-Host "|---|---:|---:|---:|"
    foreach ($h in $t.hops) {
        Write-Host ("| {0} | {1:F3} | {2:F3} | {3:F3} |" -f $h.name, $h.p50Ms, $h.p99Ms, $h.meanMs)
    }
    Write-Host ""
}
Write-Host "Saved $OutFile"
$global:LASTEXITCODE = 0
