# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Generates the test models in tests/models from the default Autodesk project template, through the Debug add-in.
  Revit 2027 must be running with the deployed Debug add-in (.\scripts\start-revit.ps1 -NoModel).
  The models contain no customer data. They are stored with Git LFS.
#>
param(
    [string]$Template = ''
)

. "$PSScriptRoot\common.ps1"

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
