param(
    [string]$HydrantExe = ".\artifacts\win-x64\hydrant.exe",
    [string]$StorePath = "$env:TEMP\hydrant-store",
    [string]$SyncRoot = "$env:TEMP\Hydrant",
    [int]$SmallFiles = 10000,
    [int]$LargeFileMb = 2048
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $HydrantExe)) {
    throw "hydrant.exe not found at '$HydrantExe'. Download from GitHub Actions artifacts or run: dotnet publish src/Hydrant.Cli -c Release -r win-x64 -o artifacts/win-x64"
}

Write-Host "=== Beat 0: Initialize CAS store ($SmallFiles small files + $LargeFileMb MB scrub fixture + 16 unaligned torture files) ==="
& $HydrantExe init-store $StorePath --small-files $SmallFiles --large-file-mb $LargeFileMb --torture-files 16 --seed 42

Write-Host "`n=== Beat 1: Start Hydrant provider in a second terminal ==="
$provider = Start-Process -FilePath $HydrantExe -ArgumentList @(
    "mount", $StorePath, $SyncRoot, "--policy", "partial", "--hydrate-mode", "range", "--latency-ms", "15", "--jitter-ms", "10"
) -PassThru
Start-Sleep -Seconds 3

try {
    Write-Host "`n=== Beat 2: Inspect placeholder (logical size vs 0 bytes on disk) ==="
    $largeFile = Join-Path $SyncRoot "media\scrub-demo-2gb.bin"
    & $HydrantExe status $largeFile

    Write-Host "`n=== Beat 3: Scrub into the middle of the 2 GB file (read 64 KB at 1 GiB) ==="
    $fs = [System.IO.File]::Open($largeFile, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
    try {
        [void]$fs.Seek(1GB, [System.IO.SeekOrigin]::Begin)
        $buf = New-Object byte[] 65536
        $read = $fs.Read($buf, 0, $buf.Length)
        Write-Host "Read $read bytes from offset 1 GiB. Notice OnDiskData << Logical size!"
    }
    finally {
        $fs.Dispose()
    }
    & $HydrantExe status $largeFile

    Write-Host "`n=== Beat 4: Free up space (dehydrate) ==="
    & $HydrantExe dehydrate $largeFile
    & $HydrantExe status $largeFile

    Write-Host "`n=== Beat 5: Torture harness (64 concurrent unaligned readers, 35% random cancels, SHA-256 verify) ==="
    & $HydrantExe torture $SyncRoot --store $StorePath --readers 64 --cancel-rate 0.35 --rounds 3 --seed 42 --dehydrate-between-rounds
    if ($LASTEXITCODE -ne 0) {
        throw "Torture harness failed with exit code $LASTEXITCODE"
    }
}
finally {
    Write-Host "`n=== Cleanup: Stop provider and unregister sync root ==="
    if (-not $provider.HasExited) {
        Stop-Process -Id $provider.Id -Force
    }
    Start-Sleep -Milliseconds 500
    & $HydrantExe unmount $SyncRoot
}
