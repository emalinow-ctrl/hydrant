#Requires -Version 7
<#
.SYNOPSIS
    Verifies that hydrantflt.sys eliminates cldflt.sys Win32 Error 327 on persistent
    --policy partial mounts (without --streaming).
#>
[CmdletBinding()]
param(
    [string] $HydrantExe = ".\artifacts\win-x64\hydrant.exe",
    [string] $Rclone = "rclone",
    [int] $Port = 18129
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$HydrantExe = (Resolve-Path $HydrantExe).Path
$Rclone = (Get-Command $Rclone).Source

$work = Join-Path $env:TEMP "hydrant-flt-verify-$PID"
New-Item -ItemType Directory -Force "$work\src", "$work\m327", "$work\m379" | Out-Null

$rng = [Random]::new(327)
$b327 = [byte[]]::new(73729); $rng.NextBytes($b327); [IO.File]::WriteAllBytes("$work\src\repro327.bin", $b327)
$b379 = [byte[]]::new(4097);  $rng.NextBytes($b379); [IO.File]::WriteAllBytes("$work\src\repro379.bin", $b379)

$srv = Start-Process $Rclone -ArgumentList @("serve","http","$work\src","--addr","127.0.0.1:$Port","--read-only") -PassThru -WindowStyle Hidden
Start-Sleep -Milliseconds 400

$p1 = Start-Process $HydrantExe -ArgumentList @("mount-http","http://127.0.0.1:$Port/repro327.bin","$work\m327","--policy","partial","--http-client","raw") -PassThru -WindowStyle Hidden
$p2 = Start-Process $HydrantExe -ArgumentList @("mount-http","http://127.0.0.1:$Port/repro379.bin","$work\m379","--policy","partial","--http-client","raw") -PassThru -WindowStyle Hidden

try {
    $f1 = "$work\m327\repro327.bin"
    $f2 = "$work\m379\repro379.bin"
    for ($i = 0; $i -lt 80; $i++) { if ((Test-Path $f1) -and (Test-Path $f2)) { break }; Start-Sleep -Milliseconds 50 }

    # Repro 327: hydrate [28672..+16384], then read 6622 bytes at odd offset 42905
    $fs1 = [IO.File]::OpenRead($f1); $buf1 = [byte[]]::new(16384); $fs1.Position = 28672; [void]$fs1.Read($buf1, 0, 16384); $fs1.Dispose()
    $fs2 = [IO.File]::OpenRead($f1); $buf2 = [byte[]]::new(6622);  $fs2.Position = 42905; $n2 = $fs2.Read($buf2, 0, 6622); $fs2.Dispose()
    $ok327 = ($n2 -eq 6622) -and ([Linq.Enumerable]::SequenceEqual($buf2, [byte[]]$b327[42905..(42905+6621)]))
    Write-Host "Repro327 (persistent partial, sync odd offset 42905): $(if ($ok327) { 'PASS' } else { 'FAIL' })"

    # Repro 379: hydrate [0..4096], then overlapped async read at odd offset 3901
    $fs3 = [IO.File]::OpenRead($f2); $buf3 = [byte[]]::new(4096); [void]$fs3.Read($buf3, 0, 4096); $fs3.Dispose()
    $fs4 = [IO.FileStream]::new($f2, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read, 1, [IO.FileOptions]::Asynchronous)
    $buf4 = [byte[]]::new(200); $fs4.Position = 3901; $n4 = $fs4.ReadAsync($buf4, 0, 200).GetAwaiter().GetResult(); $fs4.Dispose()
    $want = [byte[]]$b379[3901..4096]
    $ok379 = ($n4 -eq $want.Length) -and ([Linq.Enumerable]::SequenceEqual([byte[]]$buf4[0..($n4-1)], $want))
    Write-Host "Repro379 (persistent partial, async odd offset 3901): $(if ($ok379) { 'PASS' } else { 'FAIL' })"

    if (-not ($ok327 -and $ok379)) { exit 1 }
} finally {
    if ($p1 -and -not $p1.HasExited) { Stop-Process -Id $p1.Id -Force -ErrorAction SilentlyContinue }
    if ($p2 -and -not $p2.HasExited) { Stop-Process -Id $p2.Id -Force -ErrorAction SilentlyContinue }
    if ($srv -and -not $srv.HasExited) { Stop-Process -Id $srv.Id -Force -ErrorAction SilentlyContinue }
    & $HydrantExe unmount "$work\m327" *> $null
    & $HydrantExe unmount "$work\m379" *> $null
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
}
