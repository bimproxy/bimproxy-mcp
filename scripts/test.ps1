# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Runs the unit tests and, on request, the integration tests inside Revit 2027 and the AI evaluations.
.EXAMPLE
  .\scripts\test.ps1
  .\scripts\test.ps1 -Integration
#>
param(
    [switch]$Integration,
    [switch]$Evals
)

. "$PSScriptRoot\common.ps1"

Write-Host '== Unit and protocol tests (fake Revit)'
Invoke-Native dotnet @('test', '--solution', (Join-Path $RepoRoot 'BIMproxy.slnx'), '-c', 'Debug.R27')

if ($Integration) {
    Write-Host '== Integration tests in Revit 2027 (Revit must run the deployed Debug add-in)'
    $env:BIMPROXY_INTEGRATION = '1'
    try {
        Invoke-Native dotnet @('test', '--project', (Join-Path $RepoRoot 'tests\BIMproxy.Revit.IntegrationTests'), '-c', 'Debug.R27')
    }
    finally {
        Remove-Item Env:\BIMPROXY_INTEGRATION
    }
}

if ($Evals) {
    throw 'AI evaluations run through scripts/eval.ps1 (evals/).'
}
