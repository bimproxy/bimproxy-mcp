# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Starts Revit 2027 on a fresh working copy of a test model (never the original) and waits for BIMproxy.
  With -Instance, starts one more Revit beside those already running, on its own working copy
  (<model>-i<n>.rvt), and returns its process id; scripts/test-integration.ps1 uses it.
.EXAMPLE
  .\scripts\start-revit.ps1
  .\scripts\start-revit.ps1 -Model BIMproxy-Test-Offset.rvt -Language ENU
  .\scripts\start-revit.ps1 -NoModel
  $revitPid = .\scripts\start-revit.ps1 -Model BIMproxy-Test-Building.rvt -Instance 2 -NoWait
#>
param(
    [string]$Model = 'BIMproxy-Test-Levels.rvt',
    [ValidateSet('', 'ENU', 'FRA')][string]$Language = '',
    [switch]$NoModel,
    [switch]$Minimized,
    [int]$TimeoutSeconds = 240,
    [ValidateRange(0, 99)][int]$Instance = 0,
    # Return as soon as Revit is started (with -Instance): the caller waits for BIMproxy itself.
    [switch]$NoWait
)

. "$PSScriptRoot\common.ps1"

Wait-RevitLock

if ($NoWait -and $Instance -eq 0) {
    throw '-NoWait needs -Instance.'
}
if ($Instance -eq 0 -and @(Get-RevitProcess).Count -gt 0) {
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
        throw "Test model not found: $source. Generate it: see tests\models\README.md."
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
    $copyName = if ($Instance -gt 0) { [IO.Path]::GetFileNameWithoutExtension($Model) + "-i$Instance.rvt" } else { $Model }
    $copy = Join-Path $WorkFolder $copyName
    Copy-Item $source $copy -Force
    # Linked test models are referenced by relative path: copy them next to the working copy. Instances share them,
    # so an identical copy (one another Revit may have loaded) is left in place.
    Get-ChildItem $ModelsFolder -Filter 'BIMproxy-Test-Link*.rvt' | Where-Object { $_.Name -notmatch '\.\d{4}\.rvt$' } |
        ForEach-Object {
            $target = Join-Path $WorkFolder $_.Name
            $existing = Get-Item $target -ErrorAction SilentlyContinue
            if ($Instance -eq 0 -or -not $existing -or $existing.Length -ne $_.Length -or $existing.LastWriteTimeUtc -ne $_.LastWriteTimeUtc) {
                Copy-Item $_.FullName $target -Force
            }
        }
    $arguments += "`"$copy`""
}

$windowStyle = if ($Minimized) { @{ WindowStyle = 'Minimized' } } else { @{} }
Write-Host "Starting Revit $RevitYear $($arguments -join ' ')"
$process = if ($arguments.Count -gt 0) {
    Start-Process -FilePath $RevitExe -ArgumentList $arguments @windowStyle -PassThru
}
else {
    Start-Process -FilePath $RevitExe @windowStyle -PassThru
}
Write-Host "Revit pid $($process.Id)"
if ($NoWait) {
    return $process.Id
}

# Wait for this Revit only, never for another instance that is already running.
$previousPin = $env:BIMPROXY_REVIT_PID
$env:BIMPROXY_REVIT_PID = [string]$process.Id
try {
    $code = Invoke-DevTool @('wait-ready', "$TimeoutSeconds")
}
finally {
    $env:BIMPROXY_REVIT_PID = $previousPin
}
if ($code -ne 0) {
    throw 'BIMproxy did not become ready. Check that the add-in loaded (Revit may show a security dialog for unsigned add-ins).'
}
if ($Instance -gt 0) {
    return $process.Id
}
