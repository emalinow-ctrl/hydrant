#Requires -Version 7
<#
.SYNOPSIS
    Measures the first 64 KB read on a fresh mount, many times, and splits it into parts.

.DESCRIPTION
    compare.ps1 measures the first read once per tool, which is too noisy to tune. This
    script mounts each tool again and again, reads 64 KB from the middle of a cold file
    right after the file appears (as compare.ps1 does), and reports the median and spread.

    For Hydrant it also lines the read up with the mount's own timeline from
    `hydrant ctl timing`. Both sides use QueryPerformanceCounter, which every process on the
    machine shares, so the read splits into:

      open_ms          FileStream constructor on the placeholder
      read_ms          ReadFile of 64 KB, the number compare.ps1 calls first_read_ms minus open
      to_callback_ms   ReadFile issued until Hydrant's FETCH_DATA callback starts (kernel side)
      in_hydrant_ms    callback start until the first TRANSFER_DATA returns
      completion_ms    TRANSFER_DATA returned until ReadFile returns (kernel side)
      warm_lead_ms     how long before the read the warm-up connection was ready
                       (negative: the read arrived before the warm-up finished)

    Before anything is timed, the read code runs once against the local source file so
    PowerShell's own first-call costs don't land on whichever tool goes first.

.EXAMPLE
    .\scripts\bench\first-read.ps1 -HydrantExe .\artifacts\win-x64\hydrant.exe -Runs 15
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $HydrantExe,
    [string] $Rclone = "rclone",
    [string] $WorkDir = "C:\HydrantBench",
    [int]    $SizeMB = 512,
    [int]    $Runs = 15,
    [int]    $Seed = 42,
    [int]    $Port = 18080,
    [string] $DriveLetter = "R",
    # Each entry is one Hydrant configuration: a label, '=', then extra mount arguments.
    [string[]] $HydrantConfigs = @(
        "partial=--policy partial --unsafe-on-demand",
        "streaming=--policy progressive --unsafe-on-demand --streaming"
    ),
    [switch] $SkipRclone,
    [string] $OutFile = "first-read-results.json"
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$HydrantExe = (Resolve-Path $HydrantExe).Path
if (-not $SkipRclone) { $Rclone = (Get-Command $Rclone).Source }
$Kb64 = 65536
$Url = "http://127.0.0.1:$Port"
$Freq = [Diagnostics.Stopwatch]::Frequency

function Write-Step($text) { Write-Host "== $text" -ForegroundColor Cyan }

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

function Get-MiddleHash([string] $path) {
    $buf = [byte[]]::new($Kb64)
    $fs = [IO.File]::OpenRead($path)
    try {
        $fs.Position = [int64]($fs.Length / 2)
        $n = 0
        while ($n -lt $Kb64) { $r = $fs.Read($buf, $n, $Kb64 - $n); if ($r -le 0) { break }; $n += $r }
    } finally { $fs.Dispose() }
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]$buf[0..($n - 1)]))
}

# Opens the file and reads 64 KB from the middle, stamping QueryPerformanceCounter around each step.
function Invoke-FirstRead([string] $path) {
    $buf = [byte[]]::new($Kb64)
    $t0 = [Diagnostics.Stopwatch]::GetTimestamp()
    $fs = [IO.FileStream]::new($path, "Open", "Read", "ReadWrite", 1, [IO.FileOptions]::RandomAccess)
    try {
        $t1 = [Diagnostics.Stopwatch]::GetTimestamp()
        $fs.Position = [int64]($fs.Length / 2)
        $t2 = [Diagnostics.Stopwatch]::GetTimestamp()
        $n = 0
        while ($n -lt $Kb64) { $r = $fs.Read($buf, $n, $Kb64 - $n); if ($r -le 0) { break }; $n += $r }
        $t3 = [Diagnostics.Stopwatch]::GetTimestamp()
    } finally { $fs.Dispose() }
    [pscustomobject]@{
        OpenStart = $t0; OpenDone = $t1; ReadStart = $t2; ReadDone = $t3
        Hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([byte[]]$buf[0..($n - 1)]))
    }
}

function Ms([int64] $from, [int64] $to) {
    if ($from -le 0 -or $to -le 0) { return $null }
    [Math]::Round(($to - $from) * 1000.0 / $Freq, 3)
}

function Wait-ForFile([string] $path, [int] $timeoutSec = 60) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath $path)) {
        if ($sw.Elapsed.TotalSeconds -gt $timeoutSec) { throw "Timed out waiting for $path" }
        Start-Sleep -Milliseconds 5
    }
}

function Stop-Quietly($proc) {
    if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue; $proc.WaitForExit(10000) | Out-Null }
}

function Test-HydrantOnce([string] $label, [string[]] $extra, [int] $run) {
    $root = Join-Path $WorkDir "hydrant-first"
    $pipe = "hydrant-first-$PID-$run"
    & $HydrantExe unmount $root *> $null
    if (Test-Path $root) { Remove-Item $root -Recurse -Force }
    New-Item -ItemType Directory -Force $root | Out-Null
    $mountArgs = @("mount-http", "$Url/bench.bin", $root, "--hydrate-mode", "range", "--trace-timing", "--pipe", $pipe) + $extra
    $p = Start-Process $HydrantExe -ArgumentList $mountArgs -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $WorkDir "first-$label.log") -RedirectStandardError (Join-Path $WorkDir "first-$label.err")
    try {
        $file = Join-Path $root "bench.bin"
        Wait-ForFile $file
        $r = Invoke-FirstRead $file
        $json = (& $HydrantExe ctl timing --pipe $pipe 2>$null) -join "`n"
        $t = if ($json -and $json.Trim().StartsWith('{')) { $json | ConvertFrom-Json } else { $null }
        $tl = if ($t -and $t.PSObject.Properties['timeline']) { $t.timeline } else { $null }
        $fc = if ($t -and $t.PSObject.Properties['firstChunk']) { $t.firstChunk } else { $null }
        [pscustomobject]@{
            tool           = "hydrant-$label"
            run            = $run
            open_ms        = Ms $r.OpenStart $r.OpenDone
            read_ms        = Ms $r.ReadStart $r.ReadDone
            first_64k_ms   = Ms $r.OpenStart $r.ReadDone
            to_callback_ms = if ($tl) { Ms $r.ReadStart $tl.firstCallbackTicks } else { $null }
            in_hydrant_ms  = if ($tl) { Ms $tl.firstCallbackTicks $tl.firstTransferDoneTicks } else { $null }
            completion_ms  = if ($tl) { Ms $tl.firstTransferDoneTicks $r.ReadDone } else { $null }
            warm_lead_ms   = if ($tl -and $tl.warmUpDoneTicks -gt 0) { Ms $tl.warmUpDoneTicks $r.ReadStart } else { $null }
            connect_lead_ms = if ($tl) { Ms $tl.connectedTicks $r.ReadStart } else { $null }
            first_chunk    = $fc
            hash           = $r.Hash
        }
    } finally {
        Stop-Quietly $p
        & $HydrantExe unmount $root *> $null
    }
}

function Test-RcloneOnce([int] $run) {
    $drive = "$($DriveLetter):"
    $deadline = (Get-Date).AddSeconds(20)
    while ((Test-Path "$drive\") -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    if (Test-Path "$drive\") { throw "Drive $drive is still in use." }
    $rcAddr = "127.0.0.1:$($Port + 10)"
    $p = Start-Process $Rclone -ArgumentList @("mount", ":http:", $drive, "--http-url", $Url, "--read-only",
            "--vfs-cache-mode", "off", "--dir-cache-time", "1h", "--no-console",
            "--rc", "--rc-addr", $rcAddr, "--rc-no-auth") `
        -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $WorkDir "first-rclone.log") -RedirectStandardError (Join-Path $WorkDir "first-rclone.err")
    try {
        $file = "$drive\bench.bin"
        Wait-ForFile $file
        $r = Invoke-FirstRead $file
        [pscustomobject]@{
            tool = "rclone-off"; run = $run
            open_ms = Ms $r.OpenStart $r.OpenDone; read_ms = Ms $r.ReadStart $r.ReadDone; first_64k_ms = Ms $r.OpenStart $r.ReadDone
            to_callback_ms = $null; in_hydrant_ms = $null; completion_ms = $null; warm_lead_ms = $null; connect_lead_ms = $null
            first_chunk = $null; hash = $r.Hash
        }
    } finally {
        & $Rclone rc core/quit --url "http://$rcAddr/" *> $null
        if (-not $p.WaitForExit(15000)) { Stop-Quietly $p }
    }
}

function Get-Median([object[]] $values) {
    $v = @($values | Where-Object { $null -ne $_ } | ForEach-Object { [double]$_ } | Sort-Object)
    if ($v.Count -eq 0) { return $null }
    if ($v.Count % 2 -eq 1) { return [Math]::Round($v[[int][Math]::Floor($v.Count / 2)], 3) }
    [Math]::Round(($v[$v.Count / 2 - 1] + $v[$v.Count / 2]) / 2, 3)
}

function Get-Quantile([object[]] $values, [double] $q) {
    $v = @($values | Where-Object { $null -ne $_ } | ForEach-Object { [double]$_ } | Sort-Object)
    if ($v.Count -eq 0) { return $null }
    [Math]::Round($v[[int][Math]::Min($v.Count - 1, [Math]::Floor($q * $v.Count))], 3)
}

# ------------------------------------------------------------------ run

New-Item -ItemType Directory -Force $WorkDir | Out-Null
$source = New-SourceFile
$expected = Get-MiddleHash $source

# Run the timed read path once on the local file so its first-call costs don't count.
[void](Invoke-FirstRead $source)
[void](Invoke-FirstRead $source)

$configs = foreach ($c in $HydrantConfigs) {
    $i = $c.IndexOf('=')
    [pscustomobject]@{ Label = $c.Substring(0, $i); Args = @($c.Substring($i + 1) -split '\s+' | Where-Object { $_ }) }
}

Write-Step "Serving $source at $Url"
$server = Start-Process $Rclone -ArgumentList @("serve", "http", (Split-Path $source), "--addr", "127.0.0.1:$Port", "--read-only") `
    -PassThru -WindowStyle Hidden -RedirectStandardError (Join-Path $WorkDir "first-server.err")
$rows = [Collections.Generic.List[object]]::new()
try {
    $deadline = (Get-Date).AddSeconds(15)
    while ($true) {
        try { Invoke-WebRequest "$Url/bench.bin" -Method Head -TimeoutSec 2 | Out-Null; break }
        catch { if ((Get-Date) -gt $deadline) { throw "The HTTP server did not start." }; Start-Sleep -Milliseconds 200 }
    }

    # Interleave the tools on every run so drift on the machine hits all of them alike.
    for ($run = 1; $run -le $Runs; $run++) {
        Write-Step "Run $run of $Runs"
        foreach ($c in $configs) { $rows.Add((Test-HydrantOnce $c.Label $c.Args $run)) }
        if (-not $SkipRclone) { $rows.Add((Test-RcloneOnce $run)) }
    }
} finally {
    Stop-Quietly $server
}

$summary = [ordered]@{}
foreach ($g in ($rows | Group-Object tool)) {
    $items = @($g.Group)
    $summary[$g.Name] = [ordered]@{
        runs              = $items.Count
        bytes_ok          = @($items | Where-Object { $_.hash -ne $expected }).Count -eq 0
        first_64k_p50_ms  = Get-Median ($items.first_64k_ms)
        first_64k_p90_ms  = Get-Quantile ($items.first_64k_ms) 0.9
        open_p50_ms       = Get-Median ($items.open_ms)
        read_p50_ms       = Get-Median ($items.read_ms)
        to_callback_p50_ms = Get-Median ($items.to_callback_ms)
        in_hydrant_p50_ms = Get-Median ($items.in_hydrant_ms)
        completion_p50_ms = Get-Median ($items.completion_ms)
        warm_lead_p50_ms  = Get-Median ($items.warm_lead_ms)
        connect_lead_p50_ms = Get-Median ($items.connect_lead_ms)
        http_first_byte_p50_ms = Get-Median (@($items | ForEach-Object { if ($_.first_chunk) { $_.first_chunk.httpFirstByteMs } }))
        body_read_p50_ms  = Get-Median (@($items | ForEach-Object { if ($_.first_chunk) { $_.first_chunk.bodyReadMs } }))
        cf_execute_p50_ms = Get-Median (@($items | ForEach-Object { if ($_.first_chunk) { $_.first_chunk.cfExecuteMs } }))
    }
}

$os = Get-CimInstance Win32_OperatingSystem
$cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1).Name
[ordered]@{
    machine   = [ordered]@{ os = "$($os.Caption) $($os.Version)"; cpu = $cpu.Trim() }
    workload  = [ordered]@{ size_mb = $SizeMB; runs = $Runs; read_kb = 64 }
    summary   = $summary
    rows      = $rows
    timestamp = (Get-Date).ToUniversalTime().ToString("o")
} | ConvertTo-Json -Depth 6 | Set-Content -Encoding utf8 $OutFile

Write-Host ""
Write-Host "Every run (ms): tool run first_64k open read to_callback in_hydrant completion warm_lead | first chunk: http_first_byte body_read cf_execute total bytes"
foreach ($r in $rows) {
    $fc = $r.first_chunk
    $chunk = if ($fc) { "{0} {1} {2} {3} {4}" -f $fc.httpFirstByteMs, $fc.bodyReadMs, $fc.cfExecuteMs, $fc.totalMs, $fc.bytesTransferred } else { "-" }
    Write-Host ("  {0} {1} {2} {3} {4} {5} {6} {7} {8} | {9}" -f $r.tool, $r.run, $r.first_64k_ms, $r.open_ms, $r.read_ms,
        $r.to_callback_ms, $r.in_hydrant_ms, $r.completion_ms, $r.warm_lead_ms, $chunk)
}
Write-Host ""
Write-Host "| Tool | First 64 KB P50 (ms) | P90 (ms) | Open (ms) | Read (ms) | To callback (ms) | In Hydrant (ms) | Completion (ms) | Warm-up lead (ms) | Bytes match |"
Write-Host "|---|---:|---:|---:|---:|---:|---:|---:|---:|---|"
foreach ($k in $summary.Keys) {
    $s = $summary[$k]
    Write-Host ("| {0} | {1} | {2} | {3} | {4} | {5} | {6} | {7} | {8} | {9} |" -f $k, $s.first_64k_p50_ms, $s.first_64k_p90_ms,
        $s.open_p50_ms, $s.read_p50_ms, $s.to_callback_p50_ms, $s.in_hydrant_p50_ms, $s.completion_p50_ms, $s.warm_lead_p50_ms,
        $(if ($s.bytes_ok) { "yes" } else { "NO" }))
}
Write-Host ""
Write-Host "Saved $OutFile"
$global:LASTEXITCODE = 0
