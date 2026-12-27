param(
    [Parameter(Mandatory = $true)]
    [string]$ExternalLocation,

    [switch]$Unregister
)

$ErrorActionPreference = "Stop"

if ($Unregister) {
    Get-AppxPackage -Name "Hydrant.SyncProvider" | Remove-AppxPackage
    Write-Host "Removed sparse package Hydrant.SyncProvider."
    return
}

$resolved = (Resolve-Path $ExternalLocation).Path
$manifestDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$manifestPath = Join-Path $manifestDir "AppxManifest.xml"

Write-Host "Note: Registering a sparse MSIX requires Developer Mode enabled on Windows 11."
Write-Host "Registering '$manifestPath' with external location '$resolved'..."
Add-AppxPackage -Register $manifestPath -ExternalLocation $resolved
Write-Host "Done. Verify identity with: hydrant shell-probe <syncRoot> --mode check"
