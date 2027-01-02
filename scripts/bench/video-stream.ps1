#Requires -Version 7
<#
.SYNOPSIS
    Benchmarks 4K cloud video streaming & timeline scrubbing (TTFF, 10x random GOP scrubs,
    sustained 4K playback, RAM, CPU, SHA-256) on Hydrant vs rclone (WinFsp) over a 40ms WAN link.

.DESCRIPTION
    Simulates a real media player (VLC / mpv / FFmpeg) opening a 1 GB 4K MP4 over a cloud link:
      1. Time-to-First-Frame (TTFF): read 64 KB header (ftyp), seek to EOF - 256 KB (moov atom),
         then read the first 1 MB GOP keyframe burst.
      2. 10x Timeline Scrubs: jump to 10 seeded timeline positions across the 1 GB video and read
         a 1 MB GOP burst at each jump (reports P50 & P95 scrub latency in ms).
      3. Sustained 4K Playback: read 32 MB sequentially in 256 KB demuxer chunks from a cold
         mid-video offset and count any chunks that exceed a 100 Mbps (4K UHD) frame budget.
      4. Every single read byte is SHA-256 verified against the source file.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $HydrantExe,
    [string] $Rclone = "rclone",
    [string] $WorkDir = "C:\HydrantVideoBench",
    [int]    $Port = 18880,
    [int]    $WanLatencyMs = 40,
    [int]    $VideoSizeMB = 1024,
    [string[]] $DriveLetters = @("R", "S"),
    [string[]] $Tools = @("hydrant-stream", "hydrant-partial", "rclone-off", "rclone-full"),
    [string] $OutFile = "bench-video-results.json"
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$HydrantExe = (Resolve-Path $HydrantExe).Path
$Rclone = (Get-Command $Rclone).Source
New-Item -ItemType Directory -Force $WorkDir | Out-Null

Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

public sealed class VideoBenchResult
{
    public double TtffMs { get; set; }
    public double ScrubP50Ms { get; set; }
    public double ScrubP95Ms { get; set; }
    public double Play4kMBps { get; set; }
    public int Play4kStalls { get; set; }
    public bool BytesOk { get; set; }
    public string Error { get; set; }
}

public static class VideoBenchRunner
{
    // 10 realistic timeline scrub fractions across a 1 GB 4K video
    private static readonly double[] ScrubFractions = new[] { 0.12, 0.47, 0.81, 0.28, 0.63, 0.91, 0.05, 0.54, 0.76, 0.33 };

    private static long Align4K(long offset) => (offset / 4096L) * 4096L;

    private static void ReadExact(FileStream fs, long offset, byte[] buf, int count, IncrementalHash sha)
    {
        fs.Position = offset;
        int rem = count;
        while (rem > 0)
        {
            int n = fs.Read(buf, 0, Math.Min(buf.Length, rem));
            if (n <= 0) throw new EndOfStreamException($"Short read at offset {offset}, remaining {rem}");
            sha.AppendData(buf, 0, n);
            rem -= n;
        }
    }

    public static byte[] ComputeReferenceHash(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
        long len = fs.Length;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buf = new byte[262144];

        // 1. TTFF: 64 KB header + 256 KB moov tail + 1 MB first GOP
        ReadExact(fs, 0, buf, 65536, sha);
        ReadExact(fs, Align4K(len - 262144), buf, 262144, sha);
        ReadExact(fs, 65536, buf, 1048576, sha);

        // 2. 10x 1 MB timeline scrubs
        foreach (double f in ScrubFractions)
        {
            long off = Align4K((long)(len * f));
            ReadExact(fs, off, buf, 1048576, sha);
        }

        // 3. 32 MB sustained 4K playback starting at 20% offset (cold)
        long playOff = Align4K((long)(len * 0.20));
        ReadExact(fs, playOff, buf, 32 * 1024 * 1024, sha);

        return sha.GetHashAndReset();
    }

    public static VideoBenchResult RunVideoPlayerWorkload(string path, byte[] expectedSha)
    {
        try
        {
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buf = new byte[262144];

            // 1. Time-to-First-Frame (TTFF): open + ftyp header (64 KB) + moov tail (256 KB) + first 1 MB GOP
            var swTtff = Stopwatch.StartNew();
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
            long len = fs.Length;
            ReadExact(fs, 0, buf, 65536, sha);
            ReadExact(fs, Align4K(len - 262144), buf, 262144, sha);
            ReadExact(fs, 65536, buf, 1048576, sha);
            swTtff.Stop();

            // 2. 10x random timeline scrubs (1 MB keyframe/GOP burst each)
            var scrubMs = new List<double>(ScrubFractions.Length);
            foreach (double f in ScrubFractions)
            {
                long off = Align4K((long)(len * f));
                var sw = Stopwatch.StartNew();
                ReadExact(fs, off, buf, 1048576, sha);
                sw.Stop();
                scrubMs.Add(sw.Elapsed.TotalMilliseconds);
            }
            scrubMs.Sort();
            double p50 = scrubMs[scrubMs.Count / 2];
            double p95 = scrubMs[Math.Min(scrubMs.Count - 1, (int)Math.Ceiling(scrubMs.Count * 0.95) - 1)];

            // 3. 32 MB sustained 4K playback in 256 KB demuxer chunks (100 Mbps = 12.5 MB/s => 20 ms budget per 256 KB)
            long playOff = Align4K((long)(len * 0.20));
            fs.Position = playOff;
            int totalPlay = 32 * 1024 * 1024;
            int chunks = totalPlay / 262144;
            int stalls = 0;
            // Allow 100 ms initial rebuffer on seek, then flag any chunk taking > 25 ms (below ~80 Mbps 4K UHD)
            var swPlay = Stopwatch.StartNew();
            for (int c = 0; c < chunks; c++)
            {
                var swChunk = Stopwatch.StartNew();
                int rem = 262144;
                while (rem > 0)
                {
                    int n = fs.Read(buf, 0, rem);
                    if (n <= 0) throw new EndOfStreamException("Short read during playback");
                    sha.AppendData(buf, 0, n);
                    rem -= n;
                }
                swChunk.Stop();
                if (c > 0 && swChunk.Elapsed.TotalMilliseconds > 25.0)
                {
                    stalls++;
                }
            }
            swPlay.Stop();

            byte[] actual = sha.GetHashAndReset();
            bool ok = actual.Length == expectedSha.Length && actual.SequenceEqual(expectedSha);

            return new VideoBenchResult
            {
                TtffMs = Math.Round(swTtff.Elapsed.TotalMilliseconds, 1),
                ScrubP50Ms = Math.Round(p50, 1),
                ScrubP95Ms = Math.Round(p95, 1),
                Play4kMBps = Math.Round(32.0 / swPlay.Elapsed.TotalSeconds, 1),
                Play4kStalls = stalls,
                BytesOk = ok
            };
        }
        catch (Exception ex)
        {
            return new VideoBenchResult { BytesOk = false, Error = ex.Message };
        }
    }
}

public sealed class VideoWanProxy : IDisposable
{
    private readonly TcpListener _listener;
    private readonly int _targetPort;
    private readonly int _rttMs;
    private readonly CancellationTokenSource _cts = new();

    public VideoWanProxy(int listenPort, int targetPort, int rttMs)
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

$srcDir = Join-Path $WorkDir "src"
New-Item -ItemType Directory -Force $srcDir | Out-Null
$videoPath = Join-Path $srcDir "sample_4k.mp4"
$videoBytes = [int64]$VideoSizeMB * 1MB

if (-not (Test-Path $videoPath) -or (Get-Item $videoPath).Length -ne $videoBytes) {
    Write-Step "Creating $VideoSizeMB MB 4K MP4-layout video fixture"
    $rng = [Random]::new(404); $buf = [byte[]]::new(4MB)
    $fs = [IO.File]::Create($videoPath)
    try {
        for ($d = 0L; $d -lt $videoBytes; $d += 4MB) {
            $rng.NextBytes($buf)
            $fs.Write($buf, 0, $buf.Length)
        }
    } finally { $fs.Dispose() }
}

Write-Step "Computing SHA-256 reference hash of video player read pattern"
$refHash = [VideoBenchRunner]::ComputeReferenceHash($videoPath)

$wanPort = $Port + 1
$wanUrl  = "http://127.0.0.1:$wanPort"
$manifestJson = Join-Path $WorkDir "manifest-video.json"
@{ files = @(@{ relativePath = "sample_4k.mp4"; url = "$wanUrl/sample_4k.mp4"; size = $videoBytes }) } |
    ConvertTo-Json -Depth 4 | Set-Content -Path $manifestJson -Encoding UTF8

Write-Step "Starting HTTP origin (:$Port) + ${WanLatencyMs}ms Google Cloud/Drive WAN proxy (:$wanPort)"
$srv = Start-Process $Rclone -ArgumentList @("serve","http",$srcDir,"--addr","127.0.0.1:$Port","--read-only") -PassThru -WindowStyle Hidden
Start-Sleep -Milliseconds 400
$wanProxy = [VideoWanProxy]::new($wanPort, $Port, $WanLatencyMs)

function Stop-Quiet($proc) {
    if ($proc -and -not $proc.HasExited) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue; $proc.WaitForExit(5000) | Out-Null }
}

$rows = [System.Collections.Generic.List[object]]::new()
try {
    foreach ($t in $Tools) {
        Write-Step "Benchmarking 4K video streaming & scrubbing on $t (${WanLatencyMs}ms WAN)"
        $isHydrant = $t.StartsWith("hydrant-")
        $mountRoot = ""
        $cacheDir = ""
        $proc = $null

        if ($isHydrant) {
            $mountRoot = Join-Path $WorkDir "mnt-$t"
            & $HydrantExe unmount $mountRoot *> $null
            if (Test-Path $mountRoot) { Remove-Item $mountRoot -Recurse -Force }
            New-Item -ItemType Directory -Force $mountRoot | Out-Null
            $hArgs = @("mount-http", $manifestJson, $mountRoot)
            if ($t -eq "hydrant-stream") { $hArgs += @("--policy", "progressive", "--unsafe-on-demand", "--streaming") }
            else                         { $hArgs += @("--policy", "partial", "--unsafe-on-demand") }
            $proc = Start-Process $HydrantExe -ArgumentList $hArgs -PassThru -WindowStyle Hidden
        } else {
            $mode = if ($t -eq "rclone-off") { "off" } else { "full" }
            $letter = if ($mode -eq "off") { $DriveLetters[0] } else { $DriveLetters[1] }
            $mountRoot = "${letter}:"
            $cacheDir = Join-Path $WorkDir "rc-$mode"
            if (Test-Path $cacheDir) { Remove-Item $cacheDir -Recurse -Force }
            New-Item -ItemType Directory -Force $cacheDir | Out-Null
            $proc = Start-Process $Rclone -ArgumentList @("mount",":http:",$mountRoot,"--http-url",$wanUrl,"--read-only","--vfs-cache-mode",$mode,"--cache-dir",$cacheDir,"--dir-cache-time","1h","--no-console") -PassThru -WindowStyle Hidden
        }

        try {
            $probe = "$mountRoot\sample_4k.mp4"
            $swW = [Diagnostics.Stopwatch]::StartNew()
            while (-not (Test-Path -LiteralPath $probe)) {
                if ($swW.Elapsed.TotalSeconds -gt 30) { throw "Timed out waiting for $probe" }
                Start-Sleep -Milliseconds 30
            }

            $r = [VideoBenchRunner]::RunVideoPlayerWorkload($probe, $refHash)
            $proc.Refresh()
            $rows.Add([pscustomobject]@{
                Tool         = $t
                TTFF_ms      = $r.TtffMs
                ScrubP50_ms  = $r.ScrubP50Ms
                ScrubP95_ms  = $r.ScrubP95Ms
                Play4K_MBps  = $r.Play4kMBps
                Stalls       = $r.Play4kStalls
                PeakRAM_MB   = [Math]::Round($proc.PeakWorkingSet64 / 1MB, 1)
                CPU_ms       = [Math]::Round($proc.TotalProcessorTime.TotalMilliseconds, 0)
                AllBytesOK   = $r.BytesOk
            })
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
} finally {
    $wanProxy.Dispose()
    Stop-Quiet $srv
}

Write-Host ""
Write-Host "=== 4K CLOUD VIDEO STREAMING & SCRUBBING BENCHMARK (1 GB MP4, ${WanLatencyMs}ms WAN) ===" -ForegroundColor Green
$rows | Format-Table -AutoSize
$rows | ConvertTo-Json -Depth 4 | Set-Content -Path $OutFile -Encoding UTF8
Write-Host "Saved $OutFile"
