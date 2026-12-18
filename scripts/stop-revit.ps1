# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Closes Revit 2027 ONLY if it is safe: no document open other than unmodified working copies of the test models
  of THIS worktree, and Revit is not owned by another worktree. Never forces Revit to close.
  Exit code 3 when it is not safe (report it; never work around it).
  Exit code 4 when Revit closed but its journal shows that BIMproxy failed in that session (for example an exception
  in OnShutdown, which Revit reports with the dialog "Revit cannot run the external application BIMproxy").
  With -ProcessId, closes that Revit only (one started by start-revit.ps1 -Instance), whatever else runs.
#>
param(
    [int]$TimeoutSeconds = 120,
    # Folder whose unmodified documents may be closed; default tests/models/.work (generate-large-model.ps1 uses its own).
    [string]$SafeFolder = '',
    [int]$ProcessId = 0
)

. "$PSScriptRoot\common.ps1"

$owner = Get-RevitLockOwner
if ($owner -and $owner -ne $RepoRoot) {
    Write-Warning "Revit belongs to another worktree ($owner). Not closing it."
    exit 3
}

$revit = @(Get-RevitProcess | Where-Object { $ProcessId -eq 0 -or $_.Id -eq $ProcessId })
if ($revit.Count -eq 0) {
    Write-Host 'Revit is not running.'
    if (@(Get-RevitProcess).Count -eq 0) { Clear-RevitLock }
    exit 0
}
if ($revit.Count -gt 1) {
    Write-Warning 'Several Revit processes are running. Close them yourself.'
    exit 3
}

# The dev tool answers for the Revit being closed, not for the first one it finds.
$previousPin = $env:BIMPROXY_REVIT_PID
$env:BIMPROXY_REVIT_PID = [string]$revit[0].Id
try {
    $code = Invoke-DevTool @('can-close', $(if ($SafeFolder) { $SafeFolder } else { $WorkFolder }))
}
finally {
    $env:BIMPROXY_REVIT_PID = $previousPin
}
if ($code -eq 2) {
    # BIMproxy is not loaded in this Revit: only the home screen is considered safe.
    $title = $revit[0].MainWindowTitle
    if ($title -notmatch '\[(Accueil|Home)\]\s*$') {
        Write-Warning "Revit runs without BIMproxy and shows '$title'. Not closing it: a user document may be open."
        exit 3
    }
}
elseif ($code -ne 0) {
    Write-Warning 'Not safe to close Revit (see above). Nothing was done.'
    exit 3
}

$startedAt = $revit[0].StartTime
Write-Host 'Closing Revit...'
# Revit ignores a close request that arrives while it is busy (just after a save, for example): ask again every
# 15 s until the timeout. Still never forced.
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
$exited = $false
while (-not $exited -and (Get-Date) -lt $deadline) {
    $revit[0].Refresh()
    [void]$revit[0].CloseMainWindow()
    $exited = $revit[0].WaitForExit(15000)
}
if (-not $exited) {
    Write-Warning "Revit did not exit within $TimeoutSeconds s (a dialog may be open). It was NOT killed."
    exit 3
}
Write-Host 'Revit closed.'
if (@(Get-RevitProcess).Count -eq 0) { Clear-RevitLock }

# A failure of BIMproxy in Revit (at start, while running or while closing) is written to the journal of that session.
# With several instances the journal of this one is not known: every journal written since it started is read.
$journals = Join-Path $env:LOCALAPPDATA 'Autodesk\Revit\Autodesk Revit 2027\Journals'
foreach ($journal in @(Get-ChildItem $journals -Filter 'journal.*.txt' -ErrorAction SilentlyContinue | Where-Object { $_.LastWriteTime -ge $startedAt })) {
    $failures = @(Select-String -Path $journal.FullName -Pattern 'External_Tool_Failure|^'' +at BIMproxy\.' -ErrorAction SilentlyContinue)
    if ($failures.Count -gt 0) {
        Write-Warning "BIMproxy failed in a Revit session (see $($journal.FullName)):"
        $failures | Select-Object -First 8 | ForEach-Object { Write-Warning ('  ' + $_.Line.Trim()) }
        exit 4
    }
}
