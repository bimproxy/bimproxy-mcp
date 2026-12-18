# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Generates the test models in tests/models from the default Autodesk project template, through the Debug add-in.
  Revit 2027 must be running with the deployed Debug add-in (.\scripts\start-revit.ps1 -NoModel).
  The models contain no customer data. tests/models/README.md lists every model and its generator.
  -Large generates only the large model of the read-chaining measurement (ADR 0030) and its facts file, through
  scripts/models/generate-large-model.ps1: Revit must be closed (that script starts and closes it), and it needs the models
  above (it starts from BIMproxy-Test-Link.rvt).
.EXAMPLE
  .\scripts\models\generate-test-models.ps1          # Revit running with .\scripts\start-revit.ps1 -NoModel
  .\scripts\models\generate-test-models.ps1 -Large   # Revit closed
#>
param(
    [string]$Template = '',
    [switch]$Large
)

if ($Large) {
    & "$PSScriptRoot\generate-large-model.ps1"
    return
}

. "$PSScriptRoot\..\common.ps1"

New-Item -ItemType Directory -Path $ModelsFolder -Force | Out-Null
$arguments = @('generate-models', $ModelsFolder)
if ($Template) {
    $arguments += $Template
}

$code = Invoke-DevTool $arguments
if ($code -ne 0) {
    throw "Test model generation failed (exit $code)."
}
Get-ChildItem $ModelsFolder -Filter '*.rvt' | Format-Table Name, Length
