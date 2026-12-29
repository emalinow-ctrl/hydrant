#Requires -Version 7
<#
.SYNOPSIS
    Times plain 64 KB writes on this disk, for comparison with Hydrant's CfExecute transfers.
.DESCRIPTION
    Writes -Count blocks at seeded random 4 KB-aligned offsets into a preallocated file, three ways:
    an ordinary write, a write followed by a flush to disk, and a write-through write.
#>
param(
    [string] $WorkDir = "C:\HydrantBench",
    [int] $Count = 300,
    [int] $BlockKB = 64,
    [int] $FileMB = 1024
)
$ErrorActionPreference = "Stop"
New-Item -ItemType Directory -Force $WorkDir | Out-Null
$buf = [byte[]]::new($BlockKB * 1KB)
[Random]::new(1).NextBytes($buf)
$size = [int64]$FileMB * 1MB
$rng = [Random]::new(7)
$offsets = 1..$Count | ForEach-Object { [int64]($rng.NextInt64(($size - $buf.Length) / 4096)) * 4096 }

function Measure-Writes([string] $label, [IO.FileOptions] $options, [bool] $flush) {
    $path = Join-Path $WorkDir "diskwrite-$label.bin"
    $fs = [IO.FileStream]::new($path, "Create", "ReadWrite", "None", 1, $options)
    try {
        $fs.SetLength($size)
        $sw = [Diagnostics.Stopwatch]::StartNew()
        foreach ($o in $offsets) {
            $fs.Position = $o
            $fs.Write($buf, 0, $buf.Length)
            if ($flush) { $fs.Flush($true) }
        }
        $ms = $sw.Elapsed.TotalMilliseconds / $Count
    } finally { $fs.Dispose(); Remove-Item $path -ErrorAction SilentlyContinue }
    "| $label | {0:N3} |" -f $ms
}

"| $BlockKB KB write | ms per write |"
"|---|---:|"
Measure-Writes "ordinary" ([IO.FileOptions]::None) $false
Measure-Writes "flushed" ([IO.FileOptions]::None) $true
Measure-Writes "write-through" ([IO.FileOptions]::WriteThrough) $false
