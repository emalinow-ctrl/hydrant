param(
    [string]$HydrantExe = ".\artifacts\win-x64\hydrant.exe",
    [string]$StorePath = "$env:TEMP\hydrant-store",
    [string]$SyncRoot = "$env:TEMP\Hydrant",
    [int]$SmallFiles = 10000,
    [int]$LargeFileMb = 2048
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $HydrantExe)) {
    throw "hydrant.exe not found at '$HydrantExe'. Download from GitHub Releases or run: dotnet publish src/Hydrant.Cli -c Release -r win-x64 -o artifacts/win-x64"
}

function Start-HydrantMount([string]$Policy) {
    $log = Join-Path $env:TEMP "hydrant-demo-$Policy.log"
    $err = Join-Path $env:TEMP "hydrant-demo-$Policy.err.log"
    $unsafe = if ($Policy -in @("partial", "progressive")) { @("--unsafe-on-demand") } else { @() }
    $proc = Start-Process -FilePath $HydrantExe -ArgumentList (@(
        "mount", $StorePath, $SyncRoot, "--policy", $Policy, "--hydrate-mode", "range", "--latency-ms", "15", "--jitter-ms", "10"
    ) + $unsafe) -PassThru -NoNewWindow -RedirectStandardOutput $log -RedirectStandardError $err

    for ($i = 0; $i -lt 60 -and -not $proc.HasExited; $i++) {
        if ((Test-Path $log) -and (Select-String -Path $log -Pattern 'Hydrant connected' -Quiet)) {
            return $proc
        }
        Start-Sleep -Milliseconds 250
    }
    throw "Hydrant mount ($Policy) did not connect. See $log and $err."
}

Write-Host "=== Beat 0: Initialize CAS store ($SmallFiles small files + $LargeFileMb MB scrub fixture + 16 unaligned torture files) ==="
& $HydrantExe init-store $StorePath --small-files $SmallFiles --large-file-mb $LargeFileMb --torture-files 16 --seed 42
if ($LASTEXITCODE -ne 0) { throw "init-store failed" }

Write-Host "`n=== Beat 1: Start Hydrant provider (--policy partial --hydrate-mode range) ==="
$provider = Start-HydrantMount "partial"

try {
    Write-Host "`n=== Beat 2: Inspect placeholder (logical size vs 0 bytes on disk) ==="
    $largeFile = (Get-ChildItem (Join-Path $SyncRoot "media") -File | Select-Object -First 1).FullName
    & $HydrantExe status $largeFile

    $seekOffset = [Math]::Min(1GB, [long]([Math]::Floor(($LargeFileMb * 1MB) / 2 / 4096) * 4096))
    Write-Host "`n=== Beat 3: Scrub into the middle of the file (read 64 KB at offset $seekOffset) ==="
    $fs = [System.IO.File]::Open($largeFile, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read)
    try {
        [void]$fs.Seek($seekOffset, [System.IO.SeekOrigin]::Begin)
        $buf = New-Object byte[] 65536
        $read = $fs.Read($buf, 0, $buf.Length)
        Write-Host "Read $read bytes from offset $seekOffset. Notice OnDiskData << Logical size!"
    }
    finally {
        $fs.Dispose()
    }
    & $HydrantExe status $largeFile

    Write-Host "`n=== Beat 4: Free up space (dehydrate) ==="
    & $HydrantExe dehydrate $largeFile
    & $HydrantExe status $largeFile

    # Switch to --policy full --hydrate-mode range for the unaligned 64-reader torture harness
    # (Windows cldflt.sys rejects unaligned mid-file reads across partial boundaries with Win32 327).
    Stop-Process -Id $provider.Id -Force
    Start-Sleep -Milliseconds 300
    & $HydrantExe unmount $SyncRoot | Out-Null

    Write-Host "`n=== Beat 5: Torture harness (64 concurrent unaligned readers, 35% random cancels, SHA-256 verify) ==="
    $provider = Start-HydrantMount "full"
    & $HydrantExe torture $SyncRoot --store $StorePath --readers 64 --cancel-rate 0.35 --rounds 3 --seed 42 --dehydrate-between-rounds
    if ($LASTEXITCODE -ne 0) {
        throw "Torture harness failed with exit code $LASTEXITCODE"
    }
}
finally {
    Write-Host "`n=== Cleanup: Stop provider and unregister sync root ==="
    if ($provider -and -not $provider.HasExited) {
        Stop-Process -Id $provider.Id -Force
    }
    Start-Sleep -Milliseconds 500
    & $HydrantExe unmount $SyncRoot
}
