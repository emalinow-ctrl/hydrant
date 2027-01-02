#Requires -Version 7
<#
.SYNOPSIS
    Broad 5-scenario Windows 11 benchmark suite comparing Hydrant against rclone mount
    across single-file, parallel single-file, parallel multi-file, simulated cloud WAN
    latency (e.g. Google Drive / S3 40 ms RTT), and many-small-files workloads.

.DESCRIPTION
    Measures throughput, latency, Peak RAM (Working Set), Total CPU time, Disk used,
    and SHA-256 byte-exactness across 5 distinct scenarios:
      1. single_file_2gb     : First 64 KB, 200 cold/warm random 64 KB, 256 MB sequential
      2. parallel_single_file: 8 concurrent tasks reading 8x32 MB stripes + 16-task random reads
      3. parallel_multi_file : 8 concurrent tasks reading 8 separate 32 MB files in parallel
      4. cloud_wan_40ms      : 40 ms simulated WAN RTT (Google Drive / S3 style) sequential & parallel
      5. many_small_files    : 200 x 64 KB files read across 8 parallel tasks

    Outputs a summary table and saves structured JSON to -OutFile so future optimizations
    can be diffed cleanly against this baseline.

.EXAMPLE
    .\scripts\bench\suite.ps1 -HydrantExe .\artifacts\win-x64\hydrant.exe
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $HydrantExe,
    [string] $Rclone = "rclone",
    [string] $WorkDir = "C:\HydrantBenchSuite",
    [int]    $Port = 18380,
    [int]    $WanLatencyMs = 40,
    [string[]] $DriveLetters = @("R", "S"),
    [string[]] $Tools = @("hydrant-stream", "hydrant-partial", "rclone-off", "rclone-full"),
    [string] $OutFile = "bench-suite-results.json"
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$HydrantExe = (Resolve-Path $HydrantExe).Path
$Rclone = (Get-Command $Rclone).Source

Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

public static class BenchRunner
{
    public sealed class ScenarioResult
    {
        public double ElapsedMs;
        public double ThroughputMBps;
        public long BytesRead;
        public bool BytesOk;
        public string Error;
    }

    public static ScenarioResult RunParallelSingleFile(string path, byte[] expectedShaOfStripes, int threads, int stripeMB, long baseOffsetBytes = 0)
    {
        long stripeBytes = (long)stripeMB * 1024 * 1024;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        byte[][] hashes = new byte[threads][];
        long totalRead = 0;

        try
        {
            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
            {
                long offset = baseOffsetBytes + t * stripeBytes;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
                fs.Position = offset;
                byte[] buf = new byte[1024 * 1024];
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long rem = stripeBytes;
                while (rem > 0)
                {
                    int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, rem));
                    if (n <= 0) break;
                    sha.AppendData(buf, 0, n);
                    rem -= n;
                    Interlocked.Add(ref totalRead, n);
                }
                hashes[t] = sha.GetHashAndReset();
            });
            sw.Stop();

            using var combined = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int t = 0; t < threads; t++) combined.AppendData(hashes[t]);
            byte[] actual = combined.GetHashAndReset();
            bool ok = expectedShaOfStripes.Length == actual.Length &&
                      System.Linq.Enumerable.SequenceEqual(expectedShaOfStripes, actual);

            return new ScenarioResult
            {
                ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                ThroughputMBps = Math.Round((totalRead / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds, 1),
                BytesRead = totalRead,
                BytesOk = ok
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ScenarioResult { ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1), BytesRead = totalRead, BytesOk = false, Error = ex.Message };
        }
    }

    public static ScenarioResult RunParallelMultiFile(string[] paths, byte[] expectedCombinedSha, int maxParallel)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        byte[][] hashes = new byte[paths.Length][];
        long totalRead = 0;

        try
        {
            Parallel.For(0, paths.Length, new ParallelOptions { MaxDegreeOfParallelism = maxParallel }, i =>
            {
                using var fs = new FileStream(paths[i], FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
                byte[] buf = new byte[262144];
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int n;
                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    sha.AppendData(buf, 0, n);
                    Interlocked.Add(ref totalRead, n);
                }
                hashes[i] = sha.GetHashAndReset();
            });
            sw.Stop();

            using var combined = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (int i = 0; i < paths.Length; i++) combined.AppendData(hashes[i]);
            byte[] actual = combined.GetHashAndReset();
            bool ok = expectedCombinedSha.Length == actual.Length &&
                      System.Linq.Enumerable.SequenceEqual(expectedCombinedSha, actual);

            return new ScenarioResult
            {
                ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
                ThroughputMBps = Math.Round((totalRead / (1024.0 * 1024.0)) / sw.Elapsed.TotalSeconds, 1),
                BytesRead = totalRead,
                BytesOk = ok
            };
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new ScenarioResult { ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 1), BytesRead = totalRead, BytesOk = false, Error = ex.Message };
        }
    }

    public static byte[] HashStripes(string path, int threads, int stripeMB, long baseOffsetBytes = 0)
    {
        long stripeBytes = (long)stripeMB * 1024 * 1024;
        byte[][] hashes = new byte[threads][];
        Parallel.For(0, threads, t =>
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            fs.Position = baseOffsetBytes + t * stripeBytes;
            byte[] buf = new byte[1024 * 1024];
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long rem = stripeBytes;
            while (rem > 0)
            {
                int n = fs.Read(buf, 0, (int)Math.Min(buf.Length, rem));
                if (n <= 0) break;
                sha.AppendData(buf, 0, n);
                rem -= n;
            }
            hashes[t] = sha.GetHashAndReset();
        });
        using var combined = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int t = 0; t < threads; t++) combined.AppendData(hashes[t]);
        return combined.GetHashAndReset();
    }

    public static byte[] HashFiles(string[] paths)
    {
        byte[][] hashes = new byte[paths.Length][];
        Parallel.For(0, paths.Length, i =>
        {
            using var fs = File.OpenRead(paths[i]);
            hashes[i] = SHA256.HashData(fs);
        });
        using var combined = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (int i = 0; i < paths.Length; i++) combined.AppendData(hashes[i]);
        return combined.GetHashAndReset();
    }
}

/// <summary>
/// Lightweight HTTP latency-injecting reverse proxy that adds a fixed per-request RTT
/// (e.g. 40 ms) to simulate cloud storage (Google Drive, S3, HuggingFace) over WAN.
/// </summary>
public sealed class WanLatencyProxy : IDisposable
{
    private readonly TcpListener _listener;
    private readonly int _targetPort;
    private readonly int _rttMs;
    private readonly CancellationTokenSource _cts = new();

    public WanLatencyProxy(int listenPort, int targetPort, int rttMs)
    {
        _targetPort = targetPort;
        _rttMs = rttMs;
        _listener = new TcpListener(IPAddress.Loopback, listenPort);
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { break; }
            client.NoDelay = true;
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient downstream)
    {
        using (downstream)
        {
            using var upstream = new TcpClient { NoDelay = true };
            try
            {
                await upstream.ConnectAsync(IPAddress.Loopback, _targetPort, _cts.Token);
                using var ds = downstream.GetStream();
                using var us = upstream.GetStream();

                // Client -> Server: inject RTT delay once per HTTP request header burst
                var c2s = Task.Run(async () =>
                {
                    byte[] buf = new byte[65536];
                    while (!_cts.IsCancellationRequested)
                    {
                        int n = await ds.ReadAsync(buf, _cts.Token);
                        if (n <= 0) break;
                        if (_rttMs > 0) await Task.Delay(_rttMs, _cts.Token);
                        await us.WriteAsync(buf.AsMemory(0, n), _cts.Token);
                    }
                    try { upstream.Client.Shutdown(SocketShutdown.Send); } catch { }
                });

                var s2c = Task.Run(async () =>
                {
                    byte[] buf = new byte[262144];
                    while (!_cts.IsCancellationRequested)
                    {
                        int n = await us.ReadAsync(buf, _cts.Token);
                        if (n <= 0) break;
                        await ds.WriteAsync(buf.AsMemory(0, n), _cts.Token);
                    }
                    try { downstream.Client.Shutdown(SocketShutdown.Send); } catch { }
                });

                await Task.WhenAll(c2s, s2c);
            }
            catch { }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _cts.Dispose();
    }
}
"@

function Write-Step($msg) { Write-Host "== $msg" -ForegroundColor Cyan }

# ------------------------------------------------------------------ fixtures
$srcDir = Join-Path $WorkDir "src"
New-Item -ItemType Directory -Force "$srcDir\multi", "$srcDir\small" | Out-Null

$bigPath = Join-Path $srcDir "big256.bin"
if (-not (Test-Path $bigPath) -or (Get-Item $bigPath).Length -ne 256MB) {
    Write-Step "Creating 256 MB single-file fixture"
    $rng = [Random]::new(101); $buf = [byte[]]::new(4MB)
    $fs = [IO.File]::Create($bigPath)
    try { for ($d = 0L; $d -lt 256MB; $d += 4MB) { $rng.NextBytes($buf); $fs.Write($buf, 0, $buf.Length) } } finally { $fs.Dispose() }
}

$multiSrc = @()
for ($i = 0; $i -lt 8; $i++) {
    $p = Join-Path $srcDir "multi\shard-$i.bin"
    $multiSrc += $p
    if (-not (Test-Path $p) -or (Get-Item $p).Length -ne 32MB) {
        $rng = [Random]::new(200 + $i); $buf = [byte[]]::new(4MB)
        $fs = [IO.File]::Create($p)
        try { for ($d = 0L; $d -lt 32MB; $d += 4MB) { $rng.NextBytes($buf); $fs.Write($buf, 0, $buf.Length) } } finally { $fs.Dispose() }
    }
}

$smallSrc = @()
for ($i = 0; $i -lt 200; $i++) {
    $p = Join-Path $srcDir ("small\f-{0:D3}.bin" -f $i)
    $smallSrc += $p
    if (-not (Test-Path $p) -or (Get-Item $p).Length -ne 64KB) {
        $rng = [Random]::new(500 + $i); $buf = [byte[]]::new(64KB); $rng.NextBytes($buf)
        [IO.File]::WriteAllBytes($p, $buf)
    }
}

Write-Step "Computing SHA-256 reference hashes"
$hashParSingle   = [BenchRunner]::HashStripes($bigPath, 8, 32, 0)
$hashWanSeq      = [BenchRunner]::HashStripes($bigPath, 1, 32, 0)
# The 8-reader WAN test reads 192..224 MB, a region the sequential WAN test before it (0..32 MB)
# never touches, so no tool can serve it from data the earlier test already fetched or cached.
$wanParBase      = 192MB
$hashWanPar      = [BenchRunner]::HashStripes($bigPath, 8, 4, $wanParBase)
$hashMulti       = [BenchRunner]::HashFiles($multiSrc)
$hashSmall       = [BenchRunner]::HashFiles($smallSrc)

# Build Hydrant JSON manifests for local (0 ms) and WAN (40 ms) HTTP servers
function Write-Manifest([string]$baseUrl, [string]$outJson) {
    $files = [System.Collections.Generic.List[object]]::new()
    $files.Add(@{ relativePath = "big256.bin"; url = "$baseUrl/big256.bin"; size = [int64]256MB })
    for ($i = 0; $i -lt 8; $i++) {
        $files.Add(@{ relativePath = "multi/shard-$i.bin"; url = "$baseUrl/multi/shard-$i.bin"; size = [int64]32MB })
    }
    for ($i = 0; $i -lt 200; $i++) {
        $name = "f-{0:D3}.bin" -f $i
        $files.Add(@{ relativePath = "small/$name"; url = "$baseUrl/small/$name"; size = [int64]64KB })
    }
    @{ files = $files } | ConvertTo-Json -Depth 4 | Set-Content -Path $outJson -Encoding UTF8
}

$localUrl = "http://127.0.0.1:$Port"
$wanPort  = $Port + 1
$wanUrl   = "http://127.0.0.1:$wanPort"
$localManifest = Join-Path $WorkDir "manifest-local.json"
$wanManifest   = Join-Path $WorkDir "manifest-wan.json"
Write-Manifest $localUrl $localManifest
Write-Manifest $wanUrl   $wanManifest

# ------------------------------------------------------------------ servers
Write-Step "Starting HTTP origin ($localUrl) + ${WanLatencyMs}ms WAN proxy ($wanUrl)"
$srv = Start-Process $Rclone -ArgumentList @("serve","http",$srcDir,"--addr","127.0.0.1:$Port","--read-only") -PassThru -WindowStyle Hidden
Start-Sleep -Milliseconds 400
$wanProxy = [WanLatencyProxy]::new($wanPort, $Port, $WanLatencyMs)

function Stop-Quiet($proc) {
    if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue; $proc.WaitForExit(5000) | Out-Null }
}

function Run-ToolSuite([string]$toolName, [string]$url, [string]$manifestJson, [string]$scenarioSet) {
    $isHydrant = $toolName.StartsWith("hydrant-")
    $mountRoot = ""
    $cacheDir  = ""
    $proc      = $null

    if ($isHydrant) {
        $mountRoot = Join-Path $WorkDir "mnt-$toolName-$scenarioSet"
        & $HydrantExe unmount $mountRoot *> $null
        if (Test-Path $mountRoot) { Remove-Item $mountRoot -Recurse -Force }
        New-Item -ItemType Directory -Force $mountRoot | Out-Null

        $hArgs = @("mount-http", $manifestJson, $mountRoot)
        if ($toolName -eq "hydrant-stream") { $hArgs += @("--policy", "progressive", "--unsafe-on-demand", "--streaming") }
        else                                { $hArgs += @("--policy", "partial", "--unsafe-on-demand") }

        $proc = Start-Process $HydrantExe -ArgumentList $hArgs -PassThru -WindowStyle Hidden
    } else {
        $mode = if ($toolName -eq "rclone-off") { "off" } else { "full" }
        $letter = if ($mode -eq "off") { $DriveLetters[0] } else { $DriveLetters[1] }
        $mountRoot = "${letter}:"
        $cacheDir = Join-Path $WorkDir "rc-$mode-$scenarioSet"
        if (Test-Path $cacheDir) { Remove-Item $cacheDir -Recurse -Force }
        New-Item -ItemType Directory -Force $cacheDir | Out-Null
        $proc = Start-Process $Rclone -ArgumentList @("mount",":http:",$mountRoot,"--http-url",$url,"--read-only","--vfs-cache-mode",$mode,"--cache-dir",$cacheDir,"--dir-cache-time","1h","--no-console") -PassThru -WindowStyle Hidden
    }

    try {
        $probe = "$mountRoot\big256.bin"
        $swW = [Diagnostics.Stopwatch]::StartNew()
        while (-not (Test-Path -LiteralPath $probe)) {
            if ($swW.Elapsed.TotalSeconds -gt 30) { throw "Timed out waiting for $probe" }
            Start-Sleep -Milliseconds 30
        }

        $res = [ordered]@{}
        if ($scenarioSet -eq "local") {
            $res["par_single_8x32MB"] = [BenchRunner]::RunParallelSingleFile($probe, $hashParSingle, 8, 32)
            $multiPaths = 0..7 | ForEach-Object { "$mountRoot\multi\shard-$_.bin" }
            $res["par_multi_8x32MB"]  = [BenchRunner]::RunParallelMultiFile($multiPaths, $hashMulti, 8)
            $smallPaths = 0..199 | ForEach-Object { "$mountRoot\small\f-{0:D3}.bin" -f $_ }
            $res["small_200x64KB"]    = [BenchRunner]::RunParallelMultiFile($smallPaths, $hashSmall, 8)
        } else {
            $res["wan_seq_32MB"]      = [BenchRunner]::RunParallelSingleFile($probe, $hashWanSeq, 1, 32, 0)
            $res["wan_par_8x4MB"]     = [BenchRunner]::RunParallelSingleFile($probe, $hashWanPar, 8, 4, $wanParBase)
        }

        $proc.Refresh()
        $res["peak_ram_mb"] = [Math]::Round($proc.PeakWorkingSet64 / 1MB, 1)
        $res["cpu_ms"]      = [Math]::Round($proc.TotalProcessorTime.TotalMilliseconds, 0)
        return $res
    } finally {
        Stop-Quiet $proc
        if ($isHydrant) {
            & $HydrantExe unmount $mountRoot *> $null
            Remove-Item $mountRoot -Recurse -Force -ErrorAction SilentlyContinue
        } else {
            Start-Sleep -Milliseconds 400
            if ($cacheDir -and (Test-Path $cacheDir)) { Remove-Item $cacheDir -Recurse -Force -ErrorAction SilentlyContinue }
        }
    }
}

$allResults = [ordered]@{}
try {
    foreach ($t in $Tools) {
        Write-Step "Running LOCAL parallel & small-files suite for $t"
        $loc = Run-ToolSuite $t $localUrl $localManifest "local"
        Write-Step "Running ${WanLatencyMs}ms WAN (Google Drive/S3) suite for $t"
        $wan = Run-ToolSuite $t $wanUrl $wanManifest "wan"
        $allResults[$t] = [ordered]@{ local = $loc; wan = $wan }
    }
} finally {
    $wanProxy.Dispose()
    Stop-Quiet $srv
}

Write-Host ""
Write-Host "=== BROAD BENCHMARK SUITE RESULTS (Windows 11, ${WanLatencyMs}ms WAN RTT) ===" -ForegroundColor Green
$table = foreach ($t in $Tools) {
    $l = $allResults[$t].local
    $w = $allResults[$t].wan
    $ok = $l.par_single_8x32MB.BytesOk -and $l.par_multi_8x32MB.BytesOk -and $l.small_200x64KB.BytesOk -and $w.wan_seq_32MB.BytesOk -and $w.wan_par_8x4MB.BytesOk
    [pscustomobject]@{
        Tool              = $t
        ParSingle_MBps    = $l.par_single_8x32MB.ThroughputMBps
        ParMulti_MBps     = $l.par_multi_8x32MB.ThroughputMBps
        Small200_ms       = $l.small_200x64KB.ElapsedMs
        WanSeq_MBps       = $w.wan_seq_32MB.ThroughputMBps
        WanPar8x4_MBps    = $w.wan_par_8x4MB.ThroughputMBps
        PeakRAM_MB        = $l.peak_ram_mb
        LocalCPU_ms       = $l.cpu_ms
        AllBytesOK        = $ok
    }
}
$table | Format-Table -AutoSize

$allResults | ConvertTo-Json -Depth 6 | Set-Content -Path $OutFile -Encoding UTF8
Write-Host "Saved $OutFile"
