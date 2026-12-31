#Requires -Version 7
<#
.SYNOPSIS
    Advanced multi-cloud benchmark suite for Hydrant across every supported cloud & remote backend,
    including a live WAN HuggingFace Hub (gpt2/model.safetensors, 548 MB) head-to-head vs rclone.

.DESCRIPTION
    Benchmarks and SHA-256 verifies (AllBytesOK = True) every cloud/remote backend in Hydrant:
      1. HuggingFace Hub (live WAN gpt2): hydrant-hf-raw, hydrant-hf-h2 vs rclone-off, rclone-full
      2. HTTP / CDN (40 ms WAN proxy):    hydrant-http vs rclone-off, rclone-full
      3. S3 / R2 SigV4 (40 ms WAN proxy): hydrant-s3 vs rclone-s3-off and geesefs (WinFsp)
      4. Google Drive API v3 (40 ms WAN): hydrant-gdrive
      5. Remote ZIP (40 ms WAN):          hydrant-zip (Central Directory only)
      6. Post-Quantum .hpq (ML-KEM-768):  hydrant-pq (AES-256-GCM authenticated chunks)
      7. Real S3 (opt-in, -RealS3Bucket): hydrant-s3 vs rclone-s3-off, rclone-s3-full and geesefs,
         all reading the same existing object from your own bucket over the real network.

    Every row also reports Rand256MBps: -Random256Reads single-threaded reads of 256 KB at seeded,
    256 KB-aligned random offsets. That is the block size and pattern of Mountpoint for Amazon S3's
    published random_read benchmark, so the column can be set beside its figures. The reads run
    after the 64 KB seeks and before the sequential pass; on small files some of them can land on
    ranges already read, so use an object of 1 GB or more for the real S3 run.

    GeeseFS rows run only when geesefs.exe is found (-GeeseFs, or on PATH) and WinFsp is installed.
    A missing GeeseFS is reported and skipped; it does not stop the other cases.

    The real S3 run only reads. It never writes, renames or deletes, and it mounts only the folder
    that holds -RealS3Key. Credentials come from AWS_ACCESS_KEY_ID / AWS_SECRET_ACCESS_KEY
    (and AWS_SESSION_TOKEN) in the environment and are never passed on a command line. Each tool
    reads about -RealS3SeqMB plus the random reads, so expect S3 GET requests and, outside AWS,
    data transfer charges on roughly four times that amount.

.EXAMPLE
    .\scripts\bench\cloud-matrix.ps1 -HydrantExe .\artifacts\win-x64\hydrant.exe

.EXAMPLE
    $env:AWS_ACCESS_KEY_ID = "..."; $env:AWS_SECRET_ACCESS_KEY = "..."
    .\scripts\bench\cloud-matrix.ps1 -HydrantExe .\artifacts\win-x64\hydrant.exe -SkipLiveHuggingFace `
        -RealS3Bucket my-bucket -RealS3Key datasets/shard-00.bin -RealS3Region us-east-1
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $HydrantExe,
    [string] $Rclone = "rclone",
    [string] $WorkDir = "C:\HydrantCloudMatrix",
    [int]    $WanLatencyMs = 40,
    [switch] $SkipLiveHuggingFace,
    [string] $GeeseFs = "geesefs",
    [string] $GeeseFsDrive = "T",
    [int]    $Random256Reads = 40,
    [string] $RealS3Bucket = "",
    [string] $RealS3Key = "",
    [string] $RealS3Region = "us-east-1",
    [string] $RealS3Endpoint = "",
    [int]    $RealS3Seeks = 50,
    [int]    $RealS3SeqMB = 256,
    [switch] $SkipSimulated,
    [string] $OutFile = "bench-cloud-matrix.json"
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$HydrantExe = (Resolve-Path $HydrantExe).Path
$Rclone = (Get-Command $Rclone).Source
$GeeseFsCmd = Get-Command $GeeseFs -ErrorAction SilentlyContinue
$GeeseFsExe = if ($GeeseFsCmd) { $GeeseFsCmd.Source } else { $null }
if (-not $GeeseFsExe) {
    Write-Warning "GeeseFS not found ('$GeeseFs'). GeeseFS rows will be skipped. Get geesefs-win-x64.exe from https://github.com/yandex-cloud/geesefs/releases and install WinFsp."
}
if ($RealS3Bucket -and -not $RealS3Key) { throw "-RealS3Bucket needs -RealS3Key: the existing object to read (1 GB or more is best)." }
if ($RealS3Bucket -and (-not $env:AWS_ACCESS_KEY_ID -or -not $env:AWS_SECRET_ACCESS_KEY)) {
    throw "The real S3 run reads credentials from AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY. Set them in this window first."
}
New-Item -ItemType Directory -Force $WorkDir | Out-Null

Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public sealed class CloudBenchRow
{
    public string Backend { get; set; }
    public string Tool { get; set; }
    public double ReadyMs { get; set; }
    public double First64KbMs { get; set; }
    public double RandomColdMs { get; set; }
    public double RandomWarmMs { get; set; }
    public double SeqMBps { get; set; }
    public double Rand256MBps { get; set; }
    public double PeakRamMB { get; set; }
    public bool AllBytesOK { get; set; }
    public string Notes { get; set; }
}

public static class CloudMatrixRunner
{
    public static byte[] ReadExact(FileStream fs, long offset, int length)
    {
        byte[] buf = new byte[length];
        fs.Position = offset;
        int total = 0;
        while (total < length)
        {
            int n = fs.Read(buf, total, length - total);
            if (n <= 0) break;
            total += n;
        }
        if (total != length) Array.Resize(ref buf, total);
        return buf;
    }

    public static (double firstMs, double coldMs, double warmMs, double seqMbps, string sha256, double rand256Mbps) RunFileWorkload(
        string path, int seekCount, int seqMB, int seed, int rand256Count)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1, FileOptions.RandomAccess);
        long len = fs.Length;
        int kb64 = 65536;

        // 1. First 64 KB (header / safetensors JSON)
        var sw = Stopwatch.StartNew();
        byte[] hdr = ReadExact(fs, 0, Math.Min(kb64, (int)Math.Min(int.MaxValue, len)));
        double firstMs = sw.Elapsed.TotalMilliseconds;
        sha.AppendData(hdr);

        // 2. Seeded random 64 KB cold seeks
        var rng = new Random(seed);
        long maxSlot = Math.Max(1, (len - kb64) / 4096);
        long[] offsets = new long[seekCount];
        for (int i = 0; i < seekCount; i++) offsets[i] = rng.NextInt64(maxSlot) * 4096;

        sw.Restart();
        foreach (long o in offsets)
        {
            byte[] b = ReadExact(fs, o, kb64);
            sha.AppendData(b);
        }
        double coldMs = sw.Elapsed.TotalMilliseconds;

        // 3. Same seeks warm
        sw.Restart();
        foreach (long o in offsets)
        {
            _ = ReadExact(fs, o, kb64);
        }
        double warmMs = sw.Elapsed.TotalMilliseconds;

        // 4. Seeded random 256 KB reads, aligned to 256 KB (Mountpoint's random_read block size and pattern)
        double rand256Mbps = 0;
        int kb256 = 262144;
        if (rand256Count > 0 && len >= kb256)
        {
            var rng256 = new Random(seed + 1);
            long slots256 = Math.Max(1, len / kb256);
            long readBytes = 0;
            sw.Restart();
            for (int i = 0; i < rand256Count; i++)
            {
                long o = rng256.NextInt64(slots256) * kb256;
                byte[] b = ReadExact(fs, o, (int)Math.Min(kb256, len - o));
                sha.AppendData(b);
                readBytes += b.Length;
            }
            double sec256 = Math.Max(0.0001, sw.Elapsed.TotalSeconds);
            rand256Mbps = (readBytes / (1024.0 * 1024.0)) / sec256;
        }

        // 5. Sequential read (seqMB in 256 KB chunks)
        long seqBytes = Math.Min(len, (long)seqMB * 1024 * 1024);
        byte[] seqBuf = new byte[262144];
        fs.Position = 0;
        long done = 0;
        sw.Restart();
        while (done < seqBytes)
        {
            int want = (int)Math.Min(seqBuf.Length, seqBytes - done);
            int n = fs.Read(seqBuf, 0, want);
            if (n <= 0) break;
            sha.AppendData(seqBuf, 0, n);
            done += n;
        }
        double seqSec = Math.Max(0.0001, sw.Elapsed.TotalSeconds);
        double seqMbps = (done / (1024.0 * 1024.0)) / seqSec;

        return (Math.Round(firstMs, 1), Math.Round(coldMs, 1), Math.Round(warmMs, 1), Math.Round(seqMbps, 1),
            Convert.ToHexStringLower(sha.GetHashAndReset()), Math.Round(rand256Mbps, 1));
    }

    public static byte[] CreateZipFixture(byte[] payload)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var e = zip.CreateEntry("weights/tensor.bin", CompressionLevel.NoCompression);
            using var s = e.Open();
            s.Write(payload, 0, payload.Length);
        }
        return ms.ToArray();
    }
}

public sealed class MockCloudOriginServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly byte[] _blob;
    private readonly byte[] _zipBlob;
    private readonly CancellationTokenSource _cts = new();

    public int Port { get; }

    public MockCloudOriginServer(int port, byte[] blob, byte[] zipBlob)
    {
        Port = port;
        _blob = blob;
        _zipBlob = zipBlob;
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    private async Task ServeAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); } catch { break; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    private void Handle(HttpListenerContext ctx)
    {
        try
        {
            string path = ctx.Request.Url.AbsolutePath;
            string query = ctx.Request.Url.Query ?? "";

            // Directory index for rclone :http:
            if (path == "/")
            {
                byte[] html = Encoding.UTF8.GetBytes("<html><body><a href=\"blob.bin\">blob.bin</a><a href=\"archive.zip\">archive.zip</a></body></html>");
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "text/html";
                ctx.Response.ContentLength64 = html.Length;
                ctx.Response.OutputStream.Write(html, 0, html.Length);
                ctx.Response.Close();
                return;
            }

            // S3 bucket requests (match /benchbucket or /benchbucket/): HEAD bucket, ListObjects v1 and v2.
            // The listing honours ?prefix= so clients that look up "model.bin/" as a folder (GeeseFS) see nothing there.
            if (path.TrimEnd('/').Equals("/benchbucket", StringComparison.OrdinalIgnoreCase))
            {
                if (ctx.Request.HttpMethod == "HEAD")
                {
                    ctx.Response.StatusCode = 200;
                    ctx.Response.ContentLength64 = 0;
                    ctx.Response.Close();
                    return;
                }
                string prefix = ctx.Request.QueryString["prefix"] ?? "";
                bool match = "model.bin".StartsWith(prefix, StringComparison.Ordinal);
                bool v2 = query.Contains("list-type=2");
                string contents = match
                    ? $"<Contents><Key>model.bin</Key><LastModified>2026-01-01T00:00:00.000Z</LastModified><Size>{_blob.Length}</Size><ETag>\"s3v1\"</ETag><StorageClass>STANDARD</StorageClass></Contents>"
                    : "";
                string paging = v2 ? $"<KeyCount>{(match ? 1 : 0)}</KeyCount>" : "<Marker></Marker>";
                string xml = $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Name>benchbucket</Name><Prefix>{System.Security.SecurityElement.Escape(prefix)}</Prefix>{paging}<MaxKeys>1000</MaxKeys><IsTruncated>false</IsTruncated>{contents}</ListBucketResult>";
                byte[] b = Encoding.UTF8.GetBytes(xml);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/xml";
                ctx.Response.ContentLength64 = b.Length;
                ctx.Response.OutputStream.Write(b, 0, b.Length);
                ctx.Response.Close();
                return;
            }

            // Google Drive API v3 list
            if (path.Equals("/drive/v3/files", StringComparison.OrdinalIgnoreCase))
            {
                string json = $"{{\"files\":[{{\"id\":\"gdfile1\",\"name\":\"drive-blob.bin\",\"mimeType\":\"application/octet-stream\",\"size\":\"{_blob.Length}\",\"md5Checksum\":\"00112233445566778899aabbccddeeff\"}}]}}";
                byte[] b = Encoding.UTF8.GetBytes(json);
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = b.Length;
                ctx.Response.OutputStream.Write(b, 0, b.Length);
                ctx.Response.Close();
                return;
            }

            // Unknown S3 keys (GeeseFS probes names such as "model.bin/" while looking up folders)
            if (path.StartsWith("/benchbucket/", StringComparison.OrdinalIgnoreCase) && !path.Equals("/benchbucket/model.bin", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.ContentLength64 = 0;
                ctx.Response.Close();
                return;
            }

            byte[] data = path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? _zipBlob : _blob;
            ctx.Response.Headers["Accept-Ranges"] = "bytes";
            ctx.Response.Headers["ETag"] = "\"bench-v1\"";
            ctx.Response.Headers["Last-Modified"] = "Thu, 01 Jan 2026 00:00:00 GMT";
            ctx.Response.ContentType = "application/octet-stream";

            if (ctx.Request.HttpMethod == "HEAD")
            {
                ctx.Response.StatusCode = 200;
                ctx.Response.ContentLength64 = data.Length;
                ctx.Response.Close();
                return;
            }

            string rangeHdr = ctx.Request.Headers["Range"];
            if (!string.IsNullOrEmpty(rangeHdr) && rangeHdr.StartsWith("bytes="))
            {
                string[] parts = rangeHdr.Substring(6).Split('-');
                long start = long.Parse(parts[0]);
                long end = string.IsNullOrEmpty(parts[1]) ? data.Length - 1 : Math.Min(data.Length - 1, long.Parse(parts[1]));
                int len = (int)(end - start + 1);
                ctx.Response.StatusCode = 206;
                ctx.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{data.Length}";
                ctx.Response.ContentLength64 = len;
                ctx.Response.OutputStream.Write(data, (int)start, len);
                ctx.Response.Close();
                return;
            }

            ctx.Response.StatusCode = 200;
            ctx.Response.ContentLength64 = data.Length;
            ctx.Response.OutputStream.Write(data, 0, data.Length);
            ctx.Response.Close();
        }
        catch { try { ctx.Response.Abort(); } catch { } }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
    }
}

public sealed class MatrixWanProxy : IDisposable
{
    private readonly TcpListener _listener;
    private readonly int _targetPort;
    private readonly int _rttMs;
    private readonly CancellationTokenSource _cts = new();

    public MatrixWanProxy(int listenPort, int targetPort, int rttMs)
    {
        _targetPort = targetPort;
        _rttMs = rttMs;
        _listener = new TcpListener(IPAddress.Loopback, listenPort);
        _listener.Start();
        _ = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); } catch { break; }
            _ = Task.Run(() => Proxy(client));
        }
    }

    private async Task Proxy(TcpClient client)
    {
        using (client)
        using (var upstream = new TcpClient())
        {
            try
            {
                client.NoDelay = true;
                await upstream.ConnectAsync(IPAddress.Loopback, _targetPort, _cts.Token);
                upstream.NoDelay = true;
                var cs = client.GetStream();
                var us = upstream.GetStream();
                int half = Math.Max(1, _rttMs / 2);

                Task t1 = Task.Run(async () =>
                {
                    byte[] b = new byte[65536];
                    while (true)
                    {
                        int n = await cs.ReadAsync(b, _cts.Token);
                        if (n <= 0) break;
                        await Task.Delay(half, _cts.Token);
                        await us.WriteAsync(b.AsMemory(0, n), _cts.Token);
                    }
                });
                Task t2 = Task.Run(async () =>
                {
                    byte[] b = new byte[262144];
                    bool first = true;
                    while (true)
                    {
                        int n = await us.ReadAsync(b, _cts.Token);
                        if (n <= 0) break;
                        if (first) { await Task.Delay(half, _cts.Token); first = false; }
                        await cs.WriteAsync(b.AsMemory(0, n), _cts.Token);
                    }
                });
                await Task.WhenAny(t1, t2);
            }
            catch { }
        }
    }

    public void Dispose() { _cts.Cancel(); try { _listener.Stop(); } catch { } }
}

public sealed class HfIndexRedirector : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly string _targetUrl;
    private readonly CancellationTokenSource _cts = new();

    public HfIndexRedirector(int port, string targetUrl)
    {
        _targetUrl = targetUrl;
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _ = Task.Run(ServeAsync);
    }

    private async Task ServeAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); } catch { break; }
            _ = Task.Run(() =>
            {
                try
                {
                    if (ctx.Request.Url.AbsolutePath == "/")
                    {
                        byte[] html = Encoding.UTF8.GetBytes("<html><body><a href=\"model.safetensors\">model.safetensors</a></body></html>");
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "text/html";
                        ctx.Response.ContentLength64 = html.Length;
                        ctx.Response.OutputStream.Write(html, 0, html.Length);
                        ctx.Response.Close();
                        return;
                    }
                    ctx.Response.StatusCode = 302;
                    ctx.Response.RedirectLocation = _targetUrl;
                    ctx.Response.ContentLength64 = 0;
                    ctx.Response.Close();
                }
                catch { try { ctx.Response.Abort(); } catch { } }
            });
        }
    }

    public void Dispose() { _cts.Cancel(); try { _listener.Stop(); _listener.Close(); } catch { } }
}
"@

function Stop-Quietly($proc) {
    if ($proc -and -not $proc.HasExited) {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        $proc.WaitForExit(10000) | Out-Null
    }
}

function Wait-Path([string]$path, [Diagnostics.Stopwatch]$sw, [int]$timeoutSec = 30) {
    while (-not (Test-Path -LiteralPath $path)) {
        if ($sw.Elapsed.TotalSeconds -gt $timeoutSec) { throw "Timed out waiting for $path" }
        Start-Sleep -Milliseconds 30
    }
    return [Math]::Round($sw.Elapsed.TotalMilliseconds, 1)
}

function Invoke-HydrantCase([string]$backend, [string]$toolName, [string[]]$mountArgs, [string]$syncRoot, [string]$relFile, [int]$seeks, [int]$seqMB, [string]$expectedSha, [int]$seed = 42) {
    if (Test-Path $syncRoot) { & $HydrantExe unmount $syncRoot 2>$null | Out-Null; Remove-Item -Recurse -Force $syncRoot -ErrorAction SilentlyContinue }
    New-Item -ItemType Directory -Force $syncRoot | Out-Null
    $pipe = "hydrant-mx-" + [Guid]::NewGuid().ToString("N")
    $fullArgs = $mountArgs + @("--pipe", $pipe)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $proc = Start-Process -FilePath $HydrantExe -ArgumentList $fullArgs -PassThru -WindowStyle Hidden
    try {
        $target = Join-Path $syncRoot $relFile
        $readyMs = Wait-Path $target $sw 45
        Start-Sleep -Milliseconds 150
        $res = [CloudMatrixRunner]::RunFileWorkload($target, $seeks, $seqMB, $seed, $Random256Reads)
        $peakRam = 0.0
        try { $proc.Refresh(); $peakRam = [Math]::Round($proc.PeakWorkingSet64 / 1MB, 1) } catch {}
        $ok = if ($expectedSha) { $res.Item5 -eq $expectedSha } else { $true }
        return [pscustomobject]@{
            Backend      = $backend
            Tool         = $toolName
            ReadyMs      = $readyMs
            First64KbMs  = $res.Item1
            RandomColdMs = $res.Item2
            RandomWarmMs = $res.Item3
            SeqMBps      = $res.Item4
            Rand256MBps  = $res.Item6
            PeakRamMB    = $peakRam
            AllBytesOK   = $ok
            Sha256       = $res.Item5
        }
    } finally {
        & $HydrantExe ctl stop --pipe $pipe 2>$null | Out-Null
        if (-not $proc.WaitForExit(5000)) { Stop-Quietly $proc }
        & $HydrantExe unmount $syncRoot 2>$null | Out-Null
        Remove-Item -Recurse -Force $syncRoot -ErrorAction SilentlyContinue
    }
}

function Invoke-RcloneCase([string]$backend, [string]$toolName, [string[]]$rcloneArgs, [string]$driveLetter, [string]$relFile, [int]$seeks, [int]$seqMB, [string]$expectedSha, [int]$seed = 42) {
    return Invoke-DriveCase $Rclone $backend $toolName $rcloneArgs $driveLetter $relFile $seeks $seqMB $expectedSha $seed
}

# Any tool that mounts on a drive letter (rclone, GeeseFS on WinFsp): start it, wait for the file, run the workload, stop it.
function Invoke-DriveCase([string]$exe, [string]$backend, [string]$toolName, [string[]]$toolArgs, [string]$driveLetter, [string]$relFile, [int]$seeks, [int]$seqMB, [string]$expectedSha, [int]$seed = 42) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $proc = Start-Process -FilePath $exe -ArgumentList $toolArgs -PassThru -WindowStyle Hidden
    try {
        $target = "$($driveLetter):\$relFile"
        $readyMs = Wait-Path $target $sw 45
        $res = [CloudMatrixRunner]::RunFileWorkload($target, $seeks, $seqMB, $seed, $Random256Reads)
        $peakRam = 0.0
        try { $proc.Refresh(); $peakRam = [Math]::Round($proc.PeakWorkingSet64 / 1MB, 1) } catch {}
        $ok = if ($expectedSha) { $res.Item5 -eq $expectedSha } else { $true }
        return [pscustomobject]@{
            Backend      = $backend
            Tool         = $toolName
            ReadyMs      = $readyMs
            First64KbMs  = $res.Item1
            RandomColdMs = $res.Item2
            RandomWarmMs = $res.Item3
            SeqMBps      = $res.Item4
            Rand256MBps  = $res.Item6
            PeakRamMB    = $peakRam
            AllBytesOK   = $ok
            Sha256       = $res.Item5
        }
    } finally {
        Stop-Quietly $proc
        Start-Sleep -Milliseconds 400
    }
}

$results = [System.Collections.Generic.List[object]]::new()

# ------------------------------------------------------------------ 1. Live WAN HuggingFace Hub (gpt2, 548 MB model.safetensors)
if (-not $SkipLiveHuggingFace) {
    Write-Host "== [1/6] Live WAN HuggingFace Hub (gpt2/model.safetensors, 548 MB): Hydrant vs rclone" -ForegroundColor Cyan
    $hfRefSha = $null

    $r1 = Invoke-HydrantCase "HuggingFace (Live WAN)" "hydrant-hf-raw" `
        @("mount-hf", "gpt2", (Join-Path $WorkDir "hf-raw"), "--policy", "partial", "--streaming", "--http-client", "raw") `
        (Join-Path $WorkDir "hf-raw") "model.safetensors" 10 8 $null 42
    $hfRefSha = $r1.Sha256
    $results.Add($r1)

    $r2 = Invoke-HydrantCase "HuggingFace (Live WAN)" "hydrant-hf-http2" `
        @("mount-hf", "gpt2", (Join-Path $WorkDir "hf-h2"), "--policy", "partial", "--streaming", "--http-client", "http2") `
        (Join-Path $WorkDir "hf-h2") "model.safetensors" 10 8 $hfRefSha 42
    $results.Add($r2)

    $hfIndex = [HfIndexRedirector]::new(18979, "https://huggingface.co/gpt2/resolve/main/model.safetensors")
    try {
        $rcHfOff = Invoke-RcloneCase "HuggingFace (Live WAN)" "rclone-hf-off" `
            @("mount", ":http:", "R:", "--http-url", "http://127.0.0.1:18979/", "--vfs-cache-mode", "off", "--read-only", "--no-modtime") `
            "R" "model.safetensors" 10 8 $hfRefSha 42
        $results.Add($rcHfOff)

        $rcCache = Join-Path $WorkDir "rc-hf-cache"
        Remove-Item -Recurse -Force $rcCache -ErrorAction SilentlyContinue
        $rcHfFull = Invoke-RcloneCase "HuggingFace (Live WAN)" "rclone-hf-full" `
            @("mount", ":http:", "S:", "--http-url", "http://127.0.0.1:18979/", "--vfs-cache-mode", "full", "--cache-dir", $rcCache, "--read-only", "--no-modtime") `
            "S" "model.safetensors" 10 8 $hfRefSha 42
        $results.Add($rcHfFull)
        Remove-Item -Recurse -Force $rcCache -ErrorAction SilentlyContinue
    } finally {
        $hfIndex.Dispose()
    }
}

# ------------------------------------------------------------------ Setup 64 MB local cloud fixtures + 40 ms WAN proxy
if (-not $SkipSimulated) {
    Write-Host "== Preparing 64 MB cloud fixtures + ${WanLatencyMs}ms WAN proxy" -ForegroundColor Cyan
    $blob = [byte[]]::new(64MB)
    ([Random]::new(42)).NextBytes($blob)
    $zipBlob = [CloudMatrixRunner]::CreateZipFixture($blob)

    $refPath = Join-Path $WorkDir "ref-64mb.bin"
    [IO.File]::WriteAllBytes($refPath, $blob)
    $refRes = [CloudMatrixRunner]::RunFileWorkload($refPath, 20, 16, 42, $Random256Reads)
    $refSha = $refRes.Item5

    $originPort = 18980
    $wanPort = 18981
    $origin = [MockCloudOriginServer]::new($originPort, $blob, $zipBlob)
    $wan = [MatrixWanProxy]::new($wanPort, $originPort, $WanLatencyMs)

<<<<<<< HEAD
try {
    # ------------------------------------------------------------------ 2. HTTP / CDN (40 ms WAN)
    Write-Host "== [2/6] HTTP / CDN (${WanLatencyMs}ms WAN): Hydrant vs rclone" -ForegroundColor Cyan
    $results.Add((Invoke-HydrantCase "HTTP (${WanLatencyMs}ms WAN)" "hydrant-http" `
        @("mount-http", "http://127.0.0.1:$wanPort/blob.bin", (Join-Path $WorkDir "http-root"), "--policy", "partial", "--streaming") `
        (Join-Path $WorkDir "http-root") "blob.bin" 20 16 $refSha 42))
=======
    try {
        # ------------------------------------------------------------------ 2. HTTP / CDN (40 ms WAN)
        Write-Host "== [2/6] HTTP / CDN (${WanLatencyMs}ms WAN): Hydrant vs rclone" -ForegroundColor Cyan
        $results.Add((Invoke-HydrantCase "HTTP (${WanLatencyMs}ms WAN)" "hydrant-http" `
            @("mount-http", "http://127.0.0.1:$wanPort/blob.bin", (Join-Path $WorkDir "http-root"), "--streaming") `
            (Join-Path $WorkDir "http-root") "blob.bin" 20 16 $refSha 42))
>>>>>>> origin/main

        $results.Add((Invoke-RcloneCase "HTTP (${WanLatencyMs}ms WAN)" "rclone-http-off" `
            @("mount", ":http:", "R:", "--http-url", "http://127.0.0.1:$wanPort/", "--vfs-cache-mode", "off", "--read-only", "--no-modtime") `
            "R" "blob.bin" 20 16 $refSha 42))

<<<<<<< HEAD
    # ------------------------------------------------------------------ 3. S3 / R2 SigV4 (40 ms WAN)
    Write-Host "== [3/6] S3 / R2 SigV4 (${WanLatencyMs}ms WAN): Hydrant vs rclone" -ForegroundColor Cyan
    $results.Add((Invoke-HydrantCase "S3 SigV4 (${WanLatencyMs}ms WAN)" "hydrant-s3" `
        @("mount-s3", "http://127.0.0.1:$wanPort", "benchbucket", (Join-Path $WorkDir "s3-root"), "--region", "us-east-1", "--access-key", "AKIA", "--secret-key", "SECRET", "--policy", "partial", "--streaming") `
        (Join-Path $WorkDir "s3-root") "model.bin" 20 16 $refSha 42))
=======
        # ------------------------------------------------------------------ 3. S3 / R2 SigV4 (40 ms WAN)
        Write-Host "== [3/6] S3 / R2 SigV4 (${WanLatencyMs}ms WAN): Hydrant vs rclone and GeeseFS" -ForegroundColor Cyan
        $results.Add((Invoke-HydrantCase "S3 SigV4 (${WanLatencyMs}ms WAN)" "hydrant-s3" `
            @("mount-s3", "http://127.0.0.1:$wanPort", "benchbucket", (Join-Path $WorkDir "s3-root"), "--region", "us-east-1", "--access-key", "AKIA", "--secret-key", "SECRET", "--streaming") `
            (Join-Path $WorkDir "s3-root") "model.bin" 20 16 $refSha 42))
>>>>>>> origin/main

        $results.Add((Invoke-RcloneCase "S3 SigV4 (${WanLatencyMs}ms WAN)" "rclone-s3-off" `
            @("mount", ":s3:benchbucket", "R:", "--s3-provider", "Other", "--s3-endpoint", "http://127.0.0.1:$wanPort", "--s3-access-key-id", "AKIA", "--s3-secret-access-key", "SECRET", "--s3-force-path-style", "--vfs-cache-mode", "off", "--read-only", "--no-modtime") `
            "R" "model.bin" 20 16 $refSha 42))

<<<<<<< HEAD
    # ------------------------------------------------------------------ 4. Google Drive API v3 (40 ms WAN)
    Write-Host "== [4/6] Google Drive API v3 (${WanLatencyMs}ms WAN): Hydrant" -ForegroundColor Cyan
    $results.Add((Invoke-HydrantCase "Google Drive (${WanLatencyMs}ms WAN)" "hydrant-gdrive" `
        @("mount-gdrive", "root", (Join-Path $WorkDir "gd-root"), "--token", "bench-token", "--endpoint", "http://127.0.0.1:$wanPort/drive/v3", "--policy", "partial", "--streaming") `
        (Join-Path $WorkDir "gd-root") "drive-blob.bin" 20 16 $refSha 42))

    # ------------------------------------------------------------------ 5. Remote ZIP (40 ms WAN)
    Write-Host "== [5/6] Remote ZIP Central Directory (${WanLatencyMs}ms WAN): Hydrant" -ForegroundColor Cyan
    $results.Add((Invoke-HydrantCase "Remote ZIP (${WanLatencyMs}ms WAN)" "hydrant-zip" `
        @("mount-zip", "http://127.0.0.1:$wanPort/archive.zip", (Join-Path $WorkDir "zip-root"), "--policy", "partial", "--streaming") `
        (Join-Path $WorkDir "zip-root") "weights\tensor.bin" 20 16 $refSha 42))

    # ------------------------------------------------------------------ 6. Post-Quantum Encrypted .hpq (ML-KEM-768 + AES-256-GCM)
    Write-Host "== [6/6] Post-Quantum .hpq (ML-KEM-768 + AES-256-GCM): Hydrant" -ForegroundColor Cyan
    $pqPrefix = Join-Path $WorkDir "pq-key"
    $pqFile = Join-Path $WorkDir "model.hpq"
    & $HydrantExe keygen-pq $pqPrefix | Out-Null
    & $HydrantExe pack-pq $refPath $pqFile "$pqPrefix.pqpub" --chunk-kb 64 | Out-Null
    $results.Add((Invoke-HydrantCase "Post-Quantum (ML-KEM-768)" "hydrant-pq" `
        @("mount-pq", $pqFile, (Join-Path $WorkDir "pq-root"), "$pqPrefix.pqkey", "--policy", "partial", "--streaming") `
        (Join-Path $WorkDir "pq-root") "ref-64mb.bin" 20 16 $refSha 42))
=======
        if ($GeeseFsExe) {
            # GeeseFS reads credentials from the environment; set the mock's keys only for this case.
            $savedAk = $env:AWS_ACCESS_KEY_ID; $savedSk = $env:AWS_SECRET_ACCESS_KEY
            $env:AWS_ACCESS_KEY_ID = "AKIA"; $env:AWS_SECRET_ACCESS_KEY = "SECRET"
            try {
                $results.Add((Invoke-DriveCase $GeeseFsExe "S3 SigV4 (${WanLatencyMs}ms WAN)" "geesefs" `
                    @("--endpoint", "http://127.0.0.1:$wanPort", "--region", "us-east-1", "--no-detect", "--list-type", "2", "benchbucket", "$($GeeseFsDrive):") `
                    $GeeseFsDrive "model.bin" 20 16 $refSha 42))
            } finally {
                $env:AWS_ACCESS_KEY_ID = $savedAk; $env:AWS_SECRET_ACCESS_KEY = $savedSk
            }
        }

        # ------------------------------------------------------------------ 4. Google Drive API v3 (40 ms WAN)
        Write-Host "== [4/6] Google Drive API v3 (${WanLatencyMs}ms WAN): Hydrant" -ForegroundColor Cyan
        $results.Add((Invoke-HydrantCase "Google Drive (${WanLatencyMs}ms WAN)" "hydrant-gdrive" `
            @("mount-gdrive", "root", (Join-Path $WorkDir "gd-root"), "--token", "bench-token", "--endpoint", "http://127.0.0.1:$wanPort/drive/v3", "--streaming") `
            (Join-Path $WorkDir "gd-root") "drive-blob.bin" 20 16 $refSha 42))

        # ------------------------------------------------------------------ 5. Remote ZIP (40 ms WAN)
        Write-Host "== [5/6] Remote ZIP Central Directory (${WanLatencyMs}ms WAN): Hydrant" -ForegroundColor Cyan
        $results.Add((Invoke-HydrantCase "Remote ZIP (${WanLatencyMs}ms WAN)" "hydrant-zip" `
            @("mount-zip", "http://127.0.0.1:$wanPort/archive.zip", (Join-Path $WorkDir "zip-root"), "--streaming") `
            (Join-Path $WorkDir "zip-root") "weights\tensor.bin" 20 16 $refSha 42))

        # ------------------------------------------------------------------ 6. Post-Quantum Encrypted .hpq (ML-KEM-768 + AES-256-GCM)
        Write-Host "== [6/6] Post-Quantum .hpq (ML-KEM-768 + AES-256-GCM): Hydrant" -ForegroundColor Cyan
        $pqPrefix = Join-Path $WorkDir "pq-key"
        $pqFile = Join-Path $WorkDir "model.hpq"
        & $HydrantExe keygen-pq $pqPrefix | Out-Null
        & $HydrantExe pack-pq $refPath $pqFile "$pqPrefix.pqpub" --chunk-kb 64 | Out-Null
        $results.Add((Invoke-HydrantCase "Post-Quantum (ML-KEM-768)" "hydrant-pq" `
            @("mount-pq", $pqFile, (Join-Path $WorkDir "pq-root"), "$pqPrefix.pqkey", "--streaming") `
            (Join-Path $WorkDir "pq-root") "ref-64mb.bin" 20 16 $refSha 42))
    }
    finally {
        $wan.Dispose()
        $origin.Dispose()
    }
>>>>>>> origin/main
}

# ------------------------------------------------------------------ 7. Real S3 (opt-in): every tool reads the same existing object
if ($RealS3Bucket) {
    $endpoint = if ($RealS3Endpoint) { $RealS3Endpoint.TrimEnd('/') } else { "https://s3.$RealS3Region.amazonaws.com" }
    $key = $RealS3Key.TrimStart('/')
    $slash = $key.LastIndexOf('/')
    $prefix = if ($slash -ge 0) { $key.Substring(0, $slash + 1) } else { "" }
    $leaf = if ($slash -ge 0) { $key.Substring($slash + 1) } else { $key }
    $backend = "Real S3 ($RealS3Region)"
    Write-Host "== [Real S3] s3://$RealS3Bucket/$key via $endpoint (read-only, $RealS3Seeks x 64 KB + $Random256Reads x 256 KB random, $RealS3SeqMB MB sequential per tool)" -ForegroundColor Cyan

    # The first tool's bytes are the reference; every later tool must return the same SHA-256.
    $hArgs = @("mount-s3", $endpoint, $RealS3Bucket, (Join-Path $WorkDir "real-s3-root"), "--region", $RealS3Region, "--streaming")
    if ($prefix) { $hArgs += @("--prefix", $prefix) }
    $rHydrant = Invoke-HydrantCase $backend "hydrant-s3" $hArgs (Join-Path $WorkDir "real-s3-root") ($leaf) $RealS3Seeks $RealS3SeqMB $null 42
    $realSha = $rHydrant.Sha256
    $results.Add($rHydrant)

    $rcRemote = ":s3:$RealS3Bucket/$($prefix.TrimEnd('/'))".TrimEnd('/')
    $rcOpts = @("--s3-env-auth", "--s3-region", $RealS3Region, "--s3-endpoint", $endpoint, "--read-only", "--no-modtime")
    $rcOpts += if ($RealS3Endpoint) { @("--s3-provider", "Other", "--s3-force-path-style") } else { @("--s3-provider", "AWS") }
    $results.Add((Invoke-RcloneCase $backend "rclone-s3-off" (@("mount", $rcRemote, "R:") + $rcOpts + @("--vfs-cache-mode", "off")) `
        "R" $leaf $RealS3Seeks $RealS3SeqMB $realSha 42))

    $rcCache = Join-Path $WorkDir "rc-real-s3-cache"
    Remove-Item -Recurse -Force $rcCache -ErrorAction SilentlyContinue
    $results.Add((Invoke-RcloneCase $backend "rclone-s3-full" (@("mount", $rcRemote, "S:") + $rcOpts + @("--vfs-cache-mode", "full", "--cache-dir", $rcCache)) `
        "S" $leaf $RealS3Seeks $RealS3SeqMB $realSha 42))
    Remove-Item -Recurse -Force $rcCache -ErrorAction SilentlyContinue

    if ($GeeseFsExe) {
        $gTarget = if ($prefix) { "$($RealS3Bucket):$($prefix.TrimEnd('/'))" } else { $RealS3Bucket }
        $results.Add((Invoke-DriveCase $GeeseFsExe $backend "geesefs" `
            @("--endpoint", $endpoint, "--region", $RealS3Region, $gTarget, "$($GeeseFsDrive):") `
            $GeeseFsDrive $leaf $RealS3Seeks $RealS3SeqMB $realSha 42))
    }
}

Write-Host ""
Write-Host "=== HYDRANT MULTI-CLOUD BENCHMARK MATRIX (Windows 11, SHA-256 Verified) ===" -ForegroundColor Green
$results | Select-Object Backend, Tool, ReadyMs, First64KbMs, RandomColdMs, RandomWarmMs, Rand256MBps, SeqMBps, PeakRamMB, AllBytesOK | Format-Table -AutoSize
$results | ConvertTo-Json -Depth 4 | Set-Content -Encoding utf8 $OutFile
Write-Host "Saved $OutFile"
