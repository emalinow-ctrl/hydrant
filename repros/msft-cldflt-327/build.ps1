#Requires -Version 7
<#
.SYNOPSIS
    Compiles and optionally runs the zero-dependency Win32/cfapi.h C++ repro for cldflt.sys Error 327 & 379.
#>
[CmdletBinding()]
param(
    [switch] $Run
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$ReproDir = $PSScriptRoot
$OutDir = Join-Path $ReproDir "bin"
New-Item -ItemType Directory -Force $OutDir | Out-Null

$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw "vswhere.exe not found." }
$vsPath = (& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath).Trim()
if (-not $vsPath) { throw "MSVC x64 Build Tools not found." }
$vcvars = Join-Path $vsPath "VC\Auxiliary\Build\vcvars64.bat"

$src = Join-Path $ReproDir "repro_cldflt_327.cpp"
$exe = Join-Path $OutDir "repro_cldflt_327.exe"
$obj = Join-Path $OutDir "repro_cldflt_327.obj"

Write-Host "== Compiling repro_cldflt_327.cpp (pure Win32 + cfapi.h + cldapi.lib)..." -ForegroundColor Cyan
$cmd = "`"$vcvars`" >nul && cl.exe /nologo /W4 /WX /EHsc /O2 /Fo`"$obj`" `"$src`" /link /OUT:`"$exe`" cldapi.lib"
cmd.exe /c $cmd
if ($LASTEXITCODE -ne 0) { throw "Compilation failed (exit $LASTEXITCODE)." }

Write-Host "== Built $exe ($((Get-Item $exe).Length) bytes)" -ForegroundColor Green

if ($Run) {
    Write-Host ""
    & $exe
}
