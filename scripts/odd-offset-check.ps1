#Requires -Version 7
<#
.SYNOPSIS
    Live check that ordinary odd-offset reads on a Hydrant mount never fail with a
    kernel error (Win32 327 ERROR_OFFSET_ALIGNMENT_VIOLATION or 379 ERROR_CLOUD_FILE_NOT_SUPPORTED).

.DESCRIPTION
    Serves three seeded files over a local HTTP range server, mounts each with
    `hydrant mount-http` and the given policy flags, then runs:
      - Repro327: hydrate [28672..45056), then a cached read of 6,622 bytes at 42,905
      - Repro379: hydrate [0..4096), then an overlapped read at 3,901
      - Odd200:   200 random odd-offset sync and overlapped reads, each one twice
                  (cold, then warm, so reads straddle resident pages)
    Every read is compared byte for byte with the source. Prints one result line per
    check and a count of failures by Win32 code.

.PARAMETER MountArgs
    Extra arguments for `hydrant mount-http`, for example '--policy','partial'.
    Leave empty to test Hydrant's default policy.

.PARAMETER ExpectPolicy
    When set (partial, progressive or full), fail unless every mount registered with that policy.

.PARAMETER LatencyMb
    When above 0, also mount a file of this many MiB and time the first 64 KB read at its middle,
    to show what the policy costs a reader that wants a small slice of a big file.

.PARAMETER Rclone
    Path to rclone.exe. When set, `rclone serve http` serves the files and Python isn't needed.

.PARAMETER RequirePass
    Exit 1 when any read fails. Without it the script only reports.
#>
[CmdletBinding()]
param(
    [string] $HydrantExe = ".\artifacts\win-x64\hydrant.exe",
    [string[]] $MountArgs = @(),
    [int] $Port = 18327,
    [string] $ExpectPolicy = '',
    [int] $LatencyMb = 0,
    [string] $Rclone = '',
    [switch] $RequirePass
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$HydrantExe = (Resolve-Path $HydrantExe).Path
$work = Join-Path ([IO.Path]::GetTempPath()) "hydrant-odd-offset-$PID"
New-Item -ItemType Directory -Force "$work\src" | Out-Null

$rng = [Random]::new(327)
$files = [ordered]@{
    'repro327.bin' = 73729
    'repro379.bin' = 4097
    'odd200.bin'   = 250007
}
$data = @{}
foreach ($name in $files.Keys) {
    $b = [byte[]]::new($files[$name]); $rng.NextBytes($b)
    [IO.File]::WriteAllBytes("$work\src\$name", $b)
    $data[$name] = $b
}

if ($LatencyMb -gt 0) {
    $fsBig = [IO.File]::Create("$work\src\big.bin")
    $chunk = [byte[]]::new(1MB); $rng.NextBytes($chunk)
    for ($i = 0; $i -lt $LatencyMb; $i++) { $fsBig.Write($chunk, 0, $chunk.Length) }
    $fsBig.Dispose()
}

$srvPy = Join-Path $work 'range_srv.py'
@'
import http.server, os, socketserver, sys
root, port = sys.argv[1], int(sys.argv[2])
class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, fmt, *args): pass
    def _path(self):
        p = os.path.join(root, os.path.basename(self.path.split('?')[0]))
        return p if os.path.isfile(p) else None
    def do_HEAD(self):
        p = self._path()
        if p is None: self.send_response(404); self.end_headers(); return
        self.send_response(200); self.send_header('Accept-Ranges', 'bytes'); self.send_header('ETag', '"odd-v1"'); self.send_header('Content-Length', str(os.path.getsize(p))); self.end_headers()
    def do_GET(self):
        p = self._path()
        if p is None: self.send_response(404); self.end_headers(); return
        size = os.path.getsize(p)
        rng = self.headers.get('Range')
        st, en, code = 0, size - 1, 200
        if rng and rng.startswith('bytes='):
            s, e = rng[6:].split('-'); st = int(s); en = min(size - 1, int(e) if e else size - 1); code = 206
        self.send_response(code); self.send_header('Accept-Ranges', 'bytes'); self.send_header('ETag', '"odd-v1"')
        if code == 206: self.send_header('Content-Range', f'bytes {st}-{en}/{size}')
        self.send_header('Content-Length', str(en - st + 1)); self.end_headers()
        with open(p, 'rb') as f:
            f.seek(st); left = en - st + 1
            while left > 0:
                ch = f.read(min(left, 1 << 20))
                if not ch: break
                self.wfile.write(ch); left -= len(ch)
class S(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True
with S(('127.0.0.1', port), H) as httpd:
    httpd.serve_forever()
'@ | Set-Content -Path $srvPy

if ($Rclone) {
    $srv = Start-Process (Get-Command $Rclone).Source -ArgumentList @('serve', 'http', "$work\src", '--addr', "127.0.0.1:$Port", '--read-only') `
        -PassThru -NoNewWindow -RedirectStandardError "$work\rclone.err"
} else {
    $python = (Get-Command python -ErrorAction SilentlyContinue) ?? (Get-Command python3)
    $srv = Start-Process $python.Source -ArgumentList @($srvPy, "$work\src", "$Port") -PassThru -NoNewWindow
}
# Wait until the range server answers; a cold runner can take several seconds to start Python.
$ready = $false
for ($i = 0; $i -lt 120 -and -not $srv.HasExited; $i++) {
    try {
        $tcp = [Net.Sockets.TcpClient]::new()
        $tcp.Connect('127.0.0.1', $Port); $tcp.Dispose(); $ready = $true; break
    } catch { Start-Sleep -Milliseconds 250 }
}
if (-not $ready) { throw "The local range server did not start on port $Port" }

$mounts = @{}
$failures = [System.Collections.Generic.List[string]]::new()
$codes = @{}

function Start-Mount([string] $name) {
    $root = "$work\m-$($name -replace '\W','')"
    New-Item -ItemType Directory -Force $root | Out-Null
    $log = "$work\$name.log"
    $argv = @('mount-http', "http://127.0.0.1:$Port/$name", $root, '--http-client', 'raw') + $MountArgs
    $path = Join-Path $root $name
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        $p = Start-Process $HydrantExe -ArgumentList $argv -PassThru -NoNewWindow -RedirectStandardOutput $log -RedirectStandardError "$log.err"
        for ($i = 0; $i -lt 240; $i++) {
            if ((Test-Path $log) -and (Select-String -Path $log -Pattern 'Hydrant connected' -Quiet) -and (Test-Path $path)) { break }
            if ($p.HasExited) { break }
            Start-Sleep -Milliseconds 250
        }
        if ((Test-Path $path) -and -not $p.HasExited) { break }
        Write-Host "  [$name] mount attempt $attempt exited early (code $(if ($p.HasExited) { $p.ExitCode } else { 'running' }))"
        if (Test-Path $log) { Get-Content $log | ForEach-Object { Write-Host "  [$name] $_" } }
        if (Test-Path "$log.err") { Get-Content "$log.err" | ForEach-Object { Write-Host "  [$name] stderr: $_" } }
        if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
        & $HydrantExe unmount $root *> $null
        Start-Sleep -Seconds 2
    }
    if (-not (Test-Path $path) -or $p.HasExited) {
        Write-Host "--- mount log ($name) ---"; if (Test-Path $log) { Get-Content $log }; if (Test-Path "$log.err") { Get-Content "$log.err" }
        throw "Mount for $name did not come up"
    }
    $mounts[$name] = @{ Process = $p; Root = $root; Log = $log }
    Get-Content $log | Select-String -Pattern 'policy' | ForEach-Object { Write-Host "  [$name] $($_.Line)" }
    if (Test-Path "$log.err") { Get-Content "$log.err" | ForEach-Object { Write-Host "  [$name] stderr: $_" } }
    if ($ExpectPolicy) {
        $want = "policy=CF_HYDRATION_POLICY_$($ExpectPolicy.ToUpperInvariant())"
        if (-not (Select-String -Path $log -Pattern $want -SimpleMatch -Quiet)) { throw "Mount for $name did not register with $want" }
    }
    return $path
}

function Read-Range([string] $path, [long] $offset, [int] $length, [bool] $overlapped) {
    $buf = [byte[]]::new($length)
    $opts = if ($overlapped) { [IO.FileOptions]::Asynchronous } else { [IO.FileOptions]::None }
    $fs = [IO.FileStream]::new($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read, 1, $opts)
    try {
        $fs.Position = $offset
        $got = if ($overlapped) { $fs.ReadAsync($buf, 0, $length).GetAwaiter().GetResult() } else { $fs.Read($buf, 0, $length) }
        if ($got -lt $length) { [Array]::Resize([ref] $buf, $got) }
        return , $buf
    } finally { $fs.Dispose() }
}

function Check([string] $label, [string] $name, [string] $path, [long] $offset, [int] $length, [bool] $overlapped) {
    $src = $data[$name]
    $expLen = [int][Math]::Max(0, [Math]::Min($length, $src.Length - $offset))
    try {
        $got = Read-Range $path $offset $length $overlapped
        $want = [byte[]]::new($expLen); [Array]::Copy($src, $offset, $want, 0, $expLen)
        if ($got.Length -ne $expLen -or -not [Linq.Enumerable]::SequenceEqual($got, $want)) {
            $first = -1; $bad = 0; $zeros = 0
            for ($k = 0; $k -lt [Math]::Min($got.Length, $expLen); $k++) {
                if ($got[$k] -ne $want[$k]) { $bad++; if ($first -lt 0) { $first = $k }; if ($got[$k] -eq 0) { $zeros++ } }
            }
            $firstAbs = if ($first -ge 0) { $offset + $first } else { -1 }
            $failures.Add("$label mismatch off=$offset len=$length got=$($got.Length) exp=$expLen firstBad=+$first (file $firstAbs, page offset $($firstAbs % 4096)) badBytes=$bad zeroBytes=$zeros")
            $codes['mismatch'] = 1 + ($codes['mismatch'] ?? 0)
            return $false
        }
        return $true
    } catch {
        $ex = $_.Exception
        while ($ex.InnerException -and -not ($ex -is [IO.IOException])) { $ex = $ex.InnerException }
        $code = $ex.HResult -band 0xFFFF
        $codes["win32=$code"] = 1 + ($codes["win32=$code"] ?? 0)
        $failures.Add("$label off=$offset len=$length overlapped=$overlapped -> Win32 $code ($($ex.Message.Trim()))")
        return $false
    }
}

$exit = 0
try {
    $f327 = Start-Mount 'repro327.bin'
    $f379 = Start-Mount 'repro379.bin'
    $f200 = Start-Mount 'odd200.bin'

    [void](Check 'Repro327 warm-up' 'repro327.bin' $f327 28672 16384 $false)
    $ok327 = Check 'Repro327 sync @42905' 'repro327.bin' $f327 42905 6622 $false
    $ok327b = Check 'Repro327 overlapped @42913' 'repro327.bin' $f327 42913 6622 $true
    Write-Host "Repro327 (cached sync read at odd offset 42905 across a resident page): $(if ($ok327) {'PASS'} else {'FAIL'})"
    Write-Host "Repro327 (overlapped read at odd offset 42913 across a resident page): $(if ($ok327b) {'PASS'} else {'FAIL'})"

    [void](Check 'Repro379 warm-up' 'repro379.bin' $f379 0 4096 $false)
    $ok379 = Check 'Repro379 overlapped @3901' 'repro379.bin' $f379 3901 200 $true
    Write-Host "Repro379 (overlapped read at odd offset 3901 into the unhydrated tail): $(if ($ok379) {'PASS'} else {'FAIL'})"

    $passed = 0
    $len200 = $data['odd200.bin'].Length
    for ($i = 0; $i -lt 200; $i++) {
        $off = $rng.Next(0, $len200 - 1)
        if ($off % 2 -eq 0) { $off = [Math]::Min($len200 - 1, $off + 1) }
        $len = $rng.Next(1, 13000)
        $ov = ($i % 2 -eq 1)
        $a = Check "Odd200 #$i cold" 'odd200.bin' $f200 $off $len $ov
        $b = Check "Odd200 #$i warm" 'odd200.bin' $f200 ($off + 2) $len (-not $ov)
        if ($a -and $b) { $passed++ }
    }
    Write-Host "Odd200 (200 random odd offsets, cold then warm, sync and overlapped): $passed/200 byte-exact"

    if ($LatencyMb -gt 0) {
        $fBig = Start-Mount 'big.bin'
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $fs = [IO.File]::OpenRead($fBig); $fs.Position = [long]$LatencyMb * 1MB / 2
        $buf = [byte[]]::new(65536); [void]$fs.Read($buf, 0, 65536); $fs.Dispose()
        $sw.Stop()
        Write-Host ("Latency: first 64 KB read at the middle of a {0} MiB file took {1:N1} ms" -f $LatencyMb, $sw.Elapsed.TotalMilliseconds)
    }

    Write-Host ""
    Write-Host "Failures: $($failures.Count)"
    foreach ($k in $codes.Keys) { Write-Host "  $k : $($codes[$k])" }
    $failures | Select-Object -First 40 | ForEach-Object { Write-Host "  $_" }
    if ($failures.Count -gt 0) { $exit = 1 }
} finally {
    foreach ($m in $mounts.Values) {
        if (-not $m.Process.HasExited) { Stop-Process -Id $m.Process.Id -Force -ErrorAction SilentlyContinue }
    }
    Start-Sleep -Milliseconds 500
    foreach ($m in $mounts.Values) { & $HydrantExe unmount $m.Root *> $null }
    if ($srv -and -not $srv.HasExited) { Stop-Process -Id $srv.Id -Force -ErrorAction SilentlyContinue }
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}

if ($RequirePass -and $exit -ne 0) { exit 1 }
exit 0
