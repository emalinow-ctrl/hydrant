#Requires -Version 7
<#
.SYNOPSIS
    Benchmarks Hydrant and rclone over a real network link, against a plain HTTP client on the same link.

.DESCRIPTION
    suite.ps1 and video-stream.ps1 add a fixed delay on 127.0.0.1, with no bandwidth limit, no
    loss and no TCP ramp-up. This script reads from another machine (over Tailscale, for example),
    so those costs are real.

    Both machines create the same seeded file, so nothing has to be copied to check the bytes:

      on the server:  wan.ps1 -CreateFile C:\bench\wan.bin
                      rclone serve http C:\bench --addr <its Tailscale IP>:18090 --read-only
      on the client:  wan.ps1 -HydrantExe ... -Url http://<that IP>:18090/wan.bin

    Every round runs each tool on a fresh mount with an empty cache, and rotates the order so that
    drift on the link doesn't always hit the same tool. Each tool runs these steps, on parts of the
    file that don't overlap:

      ready_ms   start of the mount command until the file can be seen
      open_ms    opening the file, without reading. A large value means the open fetched data.
      first_ms   the first 64 KB read, in the middle of the file
      rand_ms    median of -Reads cold 64 KB reads
      scrub_ms   median of 5 cold 1 MB reads
      seq_mbps   -SeqMB MB in 1 MB blocks

    "http" is the floor: one keep-alive HttpClient sending the same ranges, with no file system.
    The summary shows medians over all rounds, and the range for the sequential speed.

    The script also records whether Microsoft Defender's real-time protection is on, because with it
    on, opening a Cloud Files placeholder can fetch the whole file.
#>
[CmdletBinding(DefaultParameterSetName = "Run")]
param(
    [Parameter(Mandatory, ParameterSetName = "Create")] [string] $CreateFile,
    [Parameter(Mandatory, ParameterSetName = "Run")] [string] $HydrantExe,
    [Parameter(Mandatory, ParameterSetName = "Run")] [string] $Url,
    [string] $Rclone = "rclone",
    [string] $WorkDir = "C:\HydrantWanBench",
    [int]    $SizeMB = 512,
    [int]    $Rounds = 3,
    [int]    $Reads = 12,
    [int]    $SeqMB = 24,
    [int]    $Seed = 74,
    [string] $DriveLetter = "R",
    [string[]] $Tools = @("http", "hydrant-stream", "hydrant-partial", "rclone-off", "rclone-full"),
    [string] $OutFile = "bench-wan-results.json"
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function New-SeededFile([string] $path) {
    if ((Test-Path $path) -and (Get-Item $path).Length -eq [int64]$SizeMB * 1MB) { return }
    New-Item -ItemType Directory -Force (Split-Path $path) | Out-Null
    $rng = [Random]::new($Seed); $buf = [byte[]]::new(1MB)
    $fs = [IO.File]::Create($path)
    try { for ($i = 0; $i -lt $SizeMB; $i++) { $rng.NextBytes($buf); $fs.Write($buf, 0, $buf.Length) } } finally { $fs.Dispose() }
}

if ($CreateFile) { New-SeededFile $CreateFile; Get-Item $CreateFile | Select-Object FullName, Length; return }
if ($SizeMB -lt 512) { throw "-SizeMB must be at least 512 so the steps don't overlap." }

$HydrantExe = (Resolve-Path $HydrantExe).Path
if ($Tools -match '^rclone') { $Rclone = (Get-Command $Rclone).Source }
New-Item -ItemType Directory -Force $WorkDir | Out-Null
$name = ([Uri]$Url).Segments[-1]
$baseUrl = $Url.Substring(0, $Url.Length - $name.Length).TrimEnd('/')
$reference = Join-Path $WorkDir "ref\$name"
New-SeededFile $reference
$ref = [IO.File]::OpenRead($reference)

Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
/// <summary>Read-only stream that turns each Read into one ranged GET on a shared keep-alive client.</summary>
public sealed class HttpFloor : IDisposable {
    readonly HttpClient _c = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 1 });
    readonly string _url;
    public HttpFloor(string url) { _url = url; using var r = _c.Send(new HttpRequestMessage(HttpMethod.Head, url)); r.EnsureSuccessStatusCode(); }
    public void Read(long offset, byte[] buf) {
        var q = new HttpRequestMessage(HttpMethod.Get, _url);
        q.Headers.Range = new RangeHeaderValue(offset, offset + buf.Length - 1);
        using var r = _c.Send(q, HttpCompletionOption.ResponseHeadersRead);
        if ((int)r.StatusCode != 206) throw new IOException("Expected 206, got " + (int)r.StatusCode);
        using var s = r.Content.ReadAsStream();
        s.ReadExactly(buf);
    }
    public void Dispose() { _c.Dispose(); }
}
"@

function Get-Median([double[]] $v) {
    $s = @($v | Sort-Object); $n = $s.Count
    if ($n % 2) { return $s[($n - 1) / 2] }
    return ($s[$n / 2 - 1] + $s[$n / 2]) / 2
}

# One read, timed, then compared with the reference file outside the timed part.
function Read-Timed($src, [int64] $offset, [int] $length) {
    $buf = [byte[]]::new($length)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    if ($src -is [HttpFloor]) { $src.Read($offset, $buf) } else { $src.Position = $offset; $src.ReadExactly($buf) }
    $ms = $sw.Elapsed.TotalMilliseconds
    $want = [byte[]]::new($length); $ref.Position = $offset; $ref.ReadExactly($want)
    if (-not [Linq.Enumerable]::SequenceEqual($buf, $want)) { $script:mismatches++ }
    return $ms
}

function Invoke-Steps([string] $path, [int] $round) {
    $script:mismatches = 0
    $rng = [Random]::new($Seed + $round)
    $half = [int64]$SizeMB * 1MB / 2
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $src = if ($path) { [IO.FileStream]::new($path, "Open", "Read", "ReadWrite", 1, [IO.FileOptions]::RandomAccess) } else { [HttpFloor]::new($Url) }
    $open = $sw.Elapsed.TotalMilliseconds
    try {
        $first = Read-Timed $src $half 64KB
        # Random reads stay in the third quarter and scrubs in the last, so they never overlap.
        $rand = 1..$Reads | ForEach-Object { Read-Timed $src ($half + 1MB + 4096 * $rng.NextInt64(($half / 2 - 2MB) / 4096)) 64KB }
        $scrub = 0..4 | ForEach-Object { Read-Timed $src ($half * 3 / 2 + $_ * 20MB + 4096 * $rng.Next(2048)) 1MB }
    } finally { if ($path) { $src.Dispose() } }
    if ($path) { $src = [IO.FileStream]::new($path, "Open", "Read", "ReadWrite", 1, [IO.FileOptions]::SequentialScan) }
    try { $seq = 0.0; for ($i = 0; $i -lt $SeqMB; $i++) { $seq += Read-Timed $src ($i * 1MB) 1MB } } finally { $src.Dispose() }
    [pscustomobject]@{
        open_ms = [Math]::Round($open, 1); first_ms = [Math]::Round($first, 1)
        rand_ms = [Math]::Round((Get-Median $rand), 1); scrub_ms = [Math]::Round((Get-Median $scrub), 1)
        seq_mbps = [Math]::Round($SeqMB / ($seq / 1000), 1); bytes_ok = $script:mismatches -eq 0
    }
}

function Wait-ForFile([string] $path, $proc, [Diagnostics.Stopwatch] $sw) {
    while (-not (Test-Path -LiteralPath $path)) {
        if ($proc.HasExited) { throw "The mount exited early with code $($proc.ExitCode)." }
        if ($sw.Elapsed.TotalSeconds -gt 60) { throw "Timed out waiting for $path" }
        Start-Sleep -Milliseconds 5
    }
    return [Math]::Round($sw.Elapsed.TotalMilliseconds, 0)
}

function Invoke-Tool([string] $tool, [int] $round) {
    if ($tool -eq "http") { return Invoke-Steps "" $round | Add-Member ready_ms 0 -PassThru }
    $log = Join-Path $WorkDir $tool
    if ($tool -like "hydrant-*") {
        $root = Join-Path $WorkDir "m-$tool-$PID-$round"
        New-Item -ItemType Directory -Force $root | Out-Null
        $mode = if ($tool -eq "hydrant-stream") { @("--policy", "progressive", "--unsafe-on-demand", "--streaming") } else { @("--policy", "partial", "--unsafe-on-demand") }
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $p = Start-Process $HydrantExe -PassThru -WindowStyle Hidden -RedirectStandardOutput "$log.log" -RedirectStandardError "$log.err" `
            -ArgumentList (@("mount-http", $Url, $root, "--http-client", "raw", "--pipe", "wan-$PID-$round") + $mode)
        try {
            $ready = Wait-ForFile "$root\$name" $p $sw
            return Invoke-Steps "$root\$name" $round | Add-Member ready_ms $ready -PassThru
        } finally {
            if (-not $p.HasExited) { $p.Kill(); [void]$p.WaitForExit(10000) }
            & $HydrantExe unmount $root *> $null
            Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
    $mode = $tool -replace '^rclone-', ''
    $drive = "$($DriveLetter):"
    if (Test-Path "$drive\") { throw "Drive $drive is in use. Pick another with -DriveLetter." }
    $cache = Join-Path $WorkDir "rclone-cache-$PID-$round"
    $rc = "127.0.0.1:18099"
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process $Rclone -PassThru -WindowStyle Hidden -RedirectStandardOutput "$log.log" -RedirectStandardError "$log.err" `
        -ArgumentList @("mount", ":http:", $drive, "--http-url", $baseUrl, "--read-only", "--vfs-cache-mode", $mode, "--cache-dir", $cache, "--no-console", "--rc", "--rc-addr", $rc, "--rc-no-auth")
    try {
        $ready = Wait-ForFile "$drive\$name" $p $sw
        return Invoke-Steps "$drive\$name" $round | Add-Member ready_ms $ready -PassThru
    } finally {
        & $Rclone rc core/quit --url "http://$rc/" *> $null
        if (-not $p.WaitForExit(15000)) { $p.Kill() }
        for ($i = 0; $i -lt 50 -and (Test-Path "$drive\"); $i++) { Start-Sleep -Milliseconds 200 }
        Remove-Item $cache -Recurse -Force -ErrorAction SilentlyContinue
    }
}

$rows = [System.Collections.Generic.List[object]]::new()
try {
    # Run the read code once on the local file so PowerShell's first-call costs don't hit the first tool.
    [void](Invoke-Steps $reference 99)
    for ($round = 0; $round -lt $Rounds; $round++) {
        for ($i = 0; $i -lt $Tools.Count; $i++) {
            $tool = $Tools[($i + $round) % $Tools.Count]
            try { $r = Invoke-Tool $tool $round } catch { Write-Warning "$tool round ${round}: $($_.Exception.Message)"; continue }
            $r | Add-Member tool $tool; $r | Add-Member round $round
            $rows.Add($r)
            Write-Host ("round {0} {1,-16} ready {2,5} open {3,8} first {4,7} rand {5,7} scrub {6,7} seq {7,6} MB/s ok={8}" -f $round, $tool, $r.ready_ms, $r.open_ms, $r.first_ms, $r.rand_ms, $r.scrub_ms, $r.seq_mbps, $r.bytes_ok)
        }
    }
} finally { $ref.Dispose() }

$summary = foreach ($tool in $Tools) {
    $t = @($rows | Where-Object tool -eq $tool)
    if (-not $t.Count) { continue }
    $o = [ordered]@{ tool = $tool; rounds = $t.Count }
    foreach ($k in "ready_ms", "open_ms", "first_ms", "rand_ms", "scrub_ms", "seq_mbps") { $o[$k] = [Math]::Round((Get-Median @($t.$k)), 1) }
    $seqRange = $t.seq_mbps | Measure-Object -Minimum -Maximum
    $o.seq_min = $seqRange.Minimum; $o.seq_max = $seqRange.Maximum
    $o.bytes_ok = -not ($t.bytes_ok -contains $false)
    [pscustomobject]$o
}

$rtp = try { [bool](Get-MpComputerStatus -ErrorAction Stop).RealTimeProtectionEnabled } catch { $null }
$os = Get-CimInstance Win32_OperatingSystem
[ordered]@{
    machine   = [ordered]@{ os = "$($os.Caption) $($os.Version)"; cpu = (Get-CimInstance Win32_Processor | Select-Object -First 1).Name.Trim(); defender_realtime = $rtp }
    workload  = [ordered]@{ size_mb = $SizeMB; rounds = $Rounds; reads = $Reads; seq_mb = $SeqMB; seed = $Seed }
    summary   = @($summary)
    rows      = $rows
    timestamp = (Get-Date).ToUniversalTime().ToString("o")
} | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 $OutFile

Write-Host ""
Write-Host "Defender real-time protection: $(if ($null -eq $rtp) { 'unknown' } elseif ($rtp) { 'on' } else { 'off' })"
Write-Host "| Tool | Ready (ms) | Open (ms) | First 64 KB (ms) | Random 64 KB (ms) | Scrub 1 MB (ms) | Sequential (MB/s) | Bytes match |"
Write-Host "|---|---:|---:|---:|---:|---:|---:|---|"
foreach ($s in $summary) {
    Write-Host ("| {0} | {1} | {2} | {3} | {4} | {5} | {6} ({7} to {8}) | {9} |" -f $s.tool, $s.ready_ms, $s.open_ms, $s.first_ms, $s.rand_ms, $s.scrub_ms, $s.seq_mbps, $s.seq_min, $s.seq_max, $(if ($s.bytes_ok) { "yes" } else { "NO" }))
}
Write-Host "Saved $OutFile"
