#Requires -Version 7
<#
.SYNOPSIS
    Builds and optionally test-signs the experimental hydrantflt.sys Windows minifilter driver.
#>
[CmdletBinding()]
param(
    [string] $WdkVersion = "",
    [string] $OutDir = "",
    [switch] $TestSign
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

$DriverDir = $PSScriptRoot
if (-not $OutDir) { $OutDir = Join-Path $DriverDir "bin\x64" }
New-Item -ItemType Directory -Force $OutDir | Out-Null

# 1. Discover WDK km headers & libs
$kitsRoot = "${env:ProgramFiles(x86)}\Windows Kits\10"
if (-not $WdkVersion) {
    $kmDirs = Get-ChildItem (Join-Path $kitsRoot "Include") -Directory -ErrorAction SilentlyContinue |
        Where-Object { Test-Path (Join-Path $_.FullName "km\fltKernel.h") } |
        Sort-Object Name -Descending
    if (-not $kmDirs) { throw "No WDK with km\fltKernel.h found under $kitsRoot\Include." }
    $WdkVersion = $kmDirs[0].Name
}

$kmInc     = Join-Path $kitsRoot "Include\$WdkVersion\km"
$sharedInc = Join-Path $kitsRoot "Include\$WdkVersion\shared"
$kmLib     = Join-Path $kitsRoot "Lib\$WdkVersion\km\x64"
if (-not (Test-Path (Join-Path $kmInc "fltKernel.h"))) { throw "Missing $kmInc\fltKernel.h" }
if (-not (Test-Path (Join-Path $kmLib "fltMgr.lib")))  { throw "Missing $kmLib\fltMgr.lib" }

# 2. Discover Visual Studio BuildTools via vswhere
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
if (-not (Test-Path $vswhere)) { throw "vswhere.exe not found." }
$vsPath = (& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath).Trim()
if (-not $vsPath) { throw "MSVC x64 Build Tools not found." }
$vcvars = Join-Path $vsPath "VC\Auxiliary\Build\vcvars64.bat"

$srcFile = Join-Path $DriverDir "hydrantflt.c"
$objFile = Join-Path $OutDir "hydrantflt.obj"
$sysFile = Join-Path $OutDir "hydrantflt.sys"
$pdbFile = Join-Path $OutDir "hydrantflt.pdb"

Write-Host "== Building hydrantflt.sys (WDK $WdkVersion)..." -ForegroundColor Cyan

$cmdLine = "`"$vcvars`" >nul && " +
    "cl.exe /nologo /c /kernel /W4 /WX /O2 /GS /guard:cf /Zi /Zp8 " +
    "/D_AMD64_ /DAMD64 /D_WIN64 /D_WIN32_WINNT=0x0A00 /DNTDDI_VERSION=0x0A00000C /DPOOL_NX_OPTIN=1 " +
    "/external:W0 /external:I`"$kmInc`" /external:I`"$sharedInc`" " +
    "/Fo`"$objFile`" /Fd`"$OutDir\vc.pdb`" `"$srcFile`" && " +
    "link.exe /nologo /DRIVER /SUBSYSTEM:NATIVE,10.00 /MACHINE:X64 /NODEFAULTLIB " +
    "/ENTRY:GsDriverEntry /INTEGRITYCHECK /GUARD:CF /OPT:REF /OPT:ICF /DEBUG " +
    "/LIBPATH:`"$kmLib`" " +
    "`"$objFile`" fltMgr.lib ntoskrnl.lib hal.lib BufferOverflowFastFailK.lib " +
    "/OUT:`"$sysFile`" /PDB:`"$pdbFile`""

cmd.exe /c $cmdLine
if ($LASTEXITCODE -ne 0) { throw "Kernel driver build failed (exit $LASTEXITCODE)." }

Copy-Item (Join-Path $DriverDir "hydrantflt.inf") (Join-Path $OutDir "hydrantflt.inf") -Force

$size = (Get-Item $sysFile).Length
Write-Host "== Built $sysFile ($size bytes)" -ForegroundColor Green

if ($TestSign) {
    $signtool = Get-ChildItem (Join-Path $kitsRoot "bin") -Filter signtool.exe -Recurse -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -like "*\x64\*" } | Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
    if (-not $signtool) { throw "signtool.exe not found." }

    $cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq "CN=HydrantTestKernel" } | Select-Object -First 1
    if (-not $cert) {
        Write-Host "== Creating self-signed test certificate CN=HydrantTestKernel..." -ForegroundColor Cyan
        $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject "CN=HydrantTestKernel" -CertStoreLocation Cert:\CurrentUser\My
    }
    & $signtool sign /v /fd SHA256 /sha1 $cert.Thumbprint $sysFile
    if ($LASTEXITCODE -ne 0) { throw "signtool failed." }
    Write-Host "== Test-signed $sysFile with $($cert.Thumbprint)" -ForegroundColor Green
}
