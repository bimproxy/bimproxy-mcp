# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Builds BIMproxy. Default: Debug for Revit 2027. Use -Revit all for every supported Revit version.
.EXAMPLE
  .\scripts\build.ps1
  .\scripts\build.ps1 -Configuration Release -Revit all
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [ValidateSet('2024', '2025', '2026', '2027', 'all')][string]$Revit = '2027'
)

. "$PSScriptRoot\common.ps1"

$years = if ($Revit -eq 'all') { @('24', '25', '26', '27') } else { @($Revit.Substring(2)) }
foreach ($year in $years) {
    $config = "$Configuration.R$year"
    Write-Host "== Building $config"
    Invoke-Native dotnet @('build', (Join-Path $RepoRoot 'BIMproxy.slnx'), '-c', $config, '-nologo', '-v', 'minimal')
}

Write-Host "== Checking formatting"
Invoke-Native dotnet @('format', 'whitespace', (Join-Path $RepoRoot 'BIMproxy.slnx'), '--verify-no-changes', '-v', 'q')
Write-Host 'Build OK.'
