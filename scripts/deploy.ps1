# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Builds the Revit 2027 add-in and copies it into the current user's Revit 2027 add-ins folder.
  Revit must be closed (its DLLs are locked): run .\scripts\stop-revit.ps1 first.
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug'
)

. "$PSScriptRoot\common.ps1"

Wait-RevitLock

if (@(Get-RevitProcess).Count -gt 0) {
    throw 'Revit is running: the add-in DLLs are locked. Run .\scripts\stop-revit.ps1 first.'
}

$config = "$Configuration.R27"
Invoke-Native dotnet @('build', (Join-Path $RepoRoot 'src\BIMproxy.Revit'), '-c', $config, '-nologo', '-v', 'minimal')
Invoke-Native dotnet @('build', (Join-Path $RepoRoot 'src\BIMproxy.Ocr'), '-c', $config, '-nologo', '-v', 'minimal')

$output = Join-Path $RepoRoot "src\BIMproxy.Revit\bin\$config\net10.0-windows"
$loader = Join-Path $RepoRoot "src\BIMproxy.Revit.Loader\bin\$config\net10.0-windows"
# Local OCR helper of the vision tools (docs/adr/0019-vision.md), deployed in an 'ocr' subfolder.
$ocr = Join-Path $RepoRoot "src\BIMproxy.Ocr\bin\$config\net10.0-windows10.0.19041.0"

# Remove what the pre-rename deploy created; shared with the packaged installer.
. (Join-Path $RepoRoot 'packaging\install-lib.ps1')
Remove-LegacyAddin -AddinsBase (Join-Path $env:APPDATA 'Autodesk\Revit\Addins')

if (Test-Path $AddinFolder) {
    Remove-Item $AddinFolder -Recurse -Force
}
New-Item -ItemType Directory -Path $AddinFolder -Force | Out-Null

Copy-Item (Join-Path $output '*') $AddinFolder -Recurse -Force -Exclude 'BIMproxy.addin'
Copy-Item (Join-Path $loader 'BIMproxy.Revit.Loader.dll') $AddinFolder -Force
Copy-Item (Join-Path $loader 'BIMproxy.Revit.Loader.pdb') $AddinFolder -Force
New-Item -ItemType Directory -Path (Join-Path $AddinFolder 'ocr') -Force | Out-Null
Copy-Item (Join-Path $ocr '*') (Join-Path $AddinFolder 'ocr') -Recurse -Force
Copy-Item (Join-Path $RepoRoot 'packaging\BIMproxy.addin') $AddinsRoot -Force

Write-Host "Deployed $config to $AddinFolder"
