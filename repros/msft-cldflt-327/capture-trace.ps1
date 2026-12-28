#Requires -Version 7
<#
.SYNOPSIS
    Captures a focused WPR (.etl) kernel + cldflt.sys + fltmgr.sys trace around repro_cldflt_327.exe
    for attaching to Windows Feedback Hub. Run from an elevated PowerShell 7 window with hydrantflt unloaded.
#>
[CmdletBinding()]
param(
    [string] $OutEtl = ""
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$ReproDir = $PSScriptRoot
$Exe = Join-Path $ReproDir "bin\repro_cldflt_327.exe"
$Wprp = Join-Path $ReproDir "cldflt-repro.wprp"
if (-not $OutEtl) { $OutEtl = Join-Path $ReproDir "bin\cldflt_error327_win11.etl" }

if (-not (Test-Path $Exe)) {
    & (Join-Path $ReproDir "build.ps1")
}

# Unload hydrantflt if present so raw cldflt.sys behavior is recorded
fltmc unload hydrantflt 2>$null | Out-Null

Write-Host "== Starting WPR trace ($Wprp!CldFltRepro.Verbose.File)..." -ForegroundColor Cyan
wpr.exe -start "$Wprp!CldFltRepro.Verbose.File" -filemode
if ($LASTEXITCODE -ne 0) { throw "wpr.exe -start failed (run from an elevated PowerShell 7 prompt)." }

try {
    & $Exe
} finally {
    Write-Host "== Stopping WPR trace -> $OutEtl" -ForegroundColor Cyan
    wpr.exe -stop $OutEtl
}

Write-Host "== Saved kernel + cldflt.sys trace to $OutEtl ($((Get-Item $OutEtl).Length) bytes)" -ForegroundColor Green
