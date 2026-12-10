# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

# Shared settings of the development scripts. Dot-source it: . "$PSScriptRoot\common.ps1"
# Compatible with Windows PowerShell 5.1 and PowerShell 7. ASCII only.

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$script:RevitYear = '2027'
$script:RevitExe = if ($env:BIMPROXY_REVIT_EXE) { $env:BIMPROXY_REVIT_EXE } else { "C:\Program Files\Autodesk\Revit $RevitYear\Revit.exe" }
$script:AddinsRoot = Join-Path $env:APPDATA "Autodesk\Revit\Addins\$RevitYear"
$script:AddinFolder = Join-Path $AddinsRoot 'BIMproxy'
$script:ModelsFolder = Join-Path $RepoRoot 'tests\models'
$script:WorkFolder = Join-Path $ModelsFolder '.work'
$script:ServerDevFolder = Join-Path $env:LOCALAPPDATA 'BIMproxy\dev\server'

function Invoke-Native {
    param([Parameter(Mandatory)][string]$FilePath, [string[]]$Arguments = @())
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code ${LASTEXITCODE}: $FilePath $($Arguments -join ' ')"
    }
}

function Get-DevToolPath {
    $path = Join-Path $RepoRoot 'tools\BIMproxy.DevTool\bin\Debug.R27\net10.0-windows\BIMproxy.DevTool.exe'
    if (-not (Test-Path $path)) {
        Invoke-Native dotnet @('build', (Join-Path $RepoRoot 'tools\BIMproxy.DevTool'), '-c', 'Debug.R27', '-v', 'q', '-nologo')
    }
    return $path
}

function Invoke-DevTool {
    param([Parameter(Mandatory)][string[]]$Arguments)
    $tool = Get-DevToolPath
    & $tool @Arguments | Out-Host
    return $LASTEXITCODE
}

function Get-RevitProcess {
    return @(Get-Process -Name 'Revit' -ErrorAction SilentlyContinue)
}

# Revit is shared by every worktree on this machine: one at a time owns it (lock file).
$script:RevitLock = Join-Path $env:LOCALAPPDATA 'BIMproxy\dev\revit.lock'

# A long run (eval.ps1) holds Revit from its first task to its last: the lock file alone is dropped whenever Revit is
# closed between two tasks, which let another worktree take Revit in between. The hold file says "<worktree>|<pid of the
# holding PowerShell>"; a hold whose process is gone is stale and removed.
$script:RevitHold = Join-Path $env:LOCALAPPDATA 'BIMproxy\dev\revit.hold'

function Get-RevitHoldOwner {
    if (-not (Test-Path $RevitHold)) { return $null }
    $parts = @((Get-Content $RevitHold -Raw).Trim().Split('|'))
    $holderPid = 0
    if ($parts.Count -ne 2 -or -not [int]::TryParse($parts[1], [ref]$holderPid) -or -not (Get-Process -Id $holderPid -ErrorAction SilentlyContinue)) {
        Remove-Item $RevitHold -Force
        return $null
    }
    return $parts[0]
}

# Worktree written in the lock file by the one that started Revit; $null when there is no lock file.
function Get-RevitLockFileOwner {
    if (-not (Test-Path $RevitLock)) { return $null }
    return (Get-Content $RevitLock -Raw).Trim()
}

function Get-RevitLockOwner {
    $holder = Get-RevitHoldOwner
    if ($holder) { return $holder }
    if (-not (Test-Path $RevitLock)) { return $null }
    $owner = (Get-Content $RevitLock -Raw).Trim()
    # A lock without a running Revit is stale.
    if (@(Get-RevitProcess).Count -eq 0) { Remove-Item $RevitLock -Force; return $null }
    return $owner
}

function Wait-RevitLock {
    param([int]$TimeoutMinutes = 90)
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    while ($true) {
        $owner = Get-RevitLockOwner
        if (-not $owner -or $owner -eq $RepoRoot) { break }
        if ((Get-Date) -gt $deadline) { throw "Revit is still used by another worktree ($owner). Report it and stop." }
        Write-Host "Revit is used by another worktree ($owner). Waiting 2 minutes..."
        Start-Sleep -Seconds 120
    }
    New-Item -ItemType Directory -Path (Split-Path $RevitLock) -Force | Out-Null
    Set-Content -Path $RevitLock -Value $RepoRoot -Encoding ASCII
}

function Enter-RevitHold {
    param([int]$TimeoutMinutes = 90)
    Wait-RevitLock -TimeoutMinutes $TimeoutMinutes
    Set-Content -Path $RevitHold -Value "$RepoRoot|$PID" -Encoding ASCII
}

function Exit-RevitHold {
    if (-not (Test-Path $RevitHold)) { return }
    $parts = @((Get-Content $RevitHold -Raw).Trim().Split('|'))
    if ($parts.Count -eq 2 -and $parts[0] -eq $RepoRoot -and $parts[1] -eq [string]$PID) { Remove-Item $RevitHold -Force }
}

function Clear-RevitLock {
    if ((Get-RevitLockOwner) -eq $RepoRoot) { Remove-Item $RevitLock -Force }
}
