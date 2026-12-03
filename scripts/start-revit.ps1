# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Starts Revit 2027 on a fresh working copy of a test model (never the original) and waits for BIMproxy.
.EXAMPLE
  .\scripts\start-revit.ps1
  .\scripts\start-revit.ps1 -Model BIMproxy-Test-Offset.rvt -Language ENU
  .\scripts\start-revit.ps1 -NoModel
#>
param(
    [string]$Model = 'BIMproxy-Test-Levels.rvt',
    [ValidateSet('', 'ENU', 'FRA')][string]$Language = '',
    [switch]$NoModel,
    [int]$TimeoutSeconds = 240
)

. "$PSScriptRoot\common.ps1"

Wait-RevitLock

if (@(Get-RevitProcess).Count -gt 0) {
    throw 'Revit is already running. Run .\scripts\stop-revit.ps1 first.'
}
if (-not (Test-Path $RevitExe)) {
    throw "Revit not found at $RevitExe (set BIMPROXY_REVIT_EXE)."
}

$arguments = @()
if ($Language) {
    $arguments += @('/language', $Language)
}

if (-not $NoModel) {
    $source = Join-Path $ModelsFolder $Model
    if (-not (Test-Path $source)) {
        throw "Test model not found: $source. Run .\scripts\generate-test-models.ps1."
    }
    # A Git LFS pointer is a small text file: Revit would show a blocking "document open failed" dialog.
    function Assert-NotLfsPointer([string]$Path) {
        $item = Get-Item $Path
        $isPointer = $item.Length -lt 1024
        if (-not $isPointer) {
            $stream = [System.IO.File]::OpenRead($Path)
            try {
                $buffer = New-Object byte[] 32
                $read = $stream.Read($buffer, 0, 32)
                $head = [System.Text.Encoding]::ASCII.GetString($buffer, 0, $read)
            }
            finally {
                $stream.Dispose()
            }
            $isPointer = $head.StartsWith('version https://git-lfs')
        }
        if ($isPointer) {
            throw "Test model is a Git LFS pointer, not a real model: $Path. Run: git lfs pull"
        }
    }
    Assert-NotLfsPointer $source
    Get-ChildItem $ModelsFolder -Filter 'BIMproxy-Test-Link*.rvt' | Where-Object { $_.Name -notmatch '\.\d{4}\.rvt$' } |
        ForEach-Object { Assert-NotLfsPointer $_.FullName }
    New-Item -ItemType Directory -Path $WorkFolder -Force | Out-Null
    $copy = Join-Path $WorkFolder $Model
    Copy-Item $source $copy -Force
# Linked test models are referenced by relative path: copy them next to the working copy.
Get-ChildItem $ModelsFolder -Filter 'BIMproxy-Test-Link*.rvt' | Where-Object { $_.Name -notmatch '\.\d{4}\.rvt$' } |
    ForEach-Object { Copy-Item $_.FullName (Join-Path $WorkFolder $_.Name) -Force }
    $arguments += "`"$copy`""
}

Write-Host "Starting Revit $RevitYear $($arguments -join ' ')"
if ($arguments.Count -gt 0) {
    Start-Process -FilePath $RevitExe -ArgumentList $arguments | Out-Null
}
else {
    Start-Process -FilePath $RevitExe | Out-Null
}

$code = Invoke-DevTool @('wait-ready', "$TimeoutSeconds")
if ($code -ne 0) {
    throw 'BIMproxy did not become ready. Check that the add-in loaded (Revit may show a security dialog for unsigned add-ins).'
}
