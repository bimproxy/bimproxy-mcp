# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Restarts the desktop AI assistants the setup connected (the restart button of the done screen). ASCII only, Windows
  PowerShell 5.1 compatible.
.DESCRIPTION
  The click on the restart button is the user's consent to close the assistants it names, but only in the polite way
  for the editors, which may hold unsaved files. -Apps is a comma-separated list of ids:
  - claude: restart-claude.ps1 (same folder) does the work (it may force-close Claude Desktop, see its header); its exit
    code is mapped (0 restarted, 5 still open, anything else an error).
  - antigravity, vscode, cursor: the executable path of the running process is recorded, every process of the app that
    has a main window gets a normal close (CloseMainWindow: the app may ask to save), and the script waits up to
    -TimeoutSeconds (20 s) for all its processes to exit. NOTHING is ever force-closed: if a process is still running,
    the app is reported "still-open" and is not started again. Otherwise it is started again from the recorded path.
  One line per app: "RESULT <id> <restarted|still-open|not-running|error|dryrun>". The setup reads these lines.
  Exit codes: 0 every app restarted (or was not running any more), 5 at least one app still open (also when another
  app failed: the RESULT lines tell which), 1 any other error.
  The parameters other than -Apps and -DryRun exist for the tests (a fake process name and path, a fake start command, a
  fake Claude script); the setup passes none of them.
.PARAMETER Apps
  Comma-separated ids among claude, antigravity, vscode, cursor.
.PARAMETER DryRun
  Prints what would be closed and started; changes nothing.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Apps,
    [string]$ProcessName,
    [string]$PathPattern,
    [int]$TimeoutSeconds = 20,
    [string]$StartCommand,
    [string]$ClaudeScript,
    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# restart-claude.ps1 sits next to this script ($PSScriptRoot is not usable in a parameter default in Windows PowerShell 5.1).
if (-not $ClaudeScript) { $ClaudeScript = Join-Path $PSScriptRoot 'restart-claude.ps1' }

# The editors: process image name and, when needed, a pattern the executable path must match.
$known = @{
    antigravity = @{ Process = 'Antigravity'; Pattern = '' }
    vscode      = @{ Process = 'Code'; Pattern = 'Microsoft VS Code' }
    cursor      = @{ Process = 'Cursor'; Pattern = '' }
}

# The processes of one editor: matching image name and, when a pattern is set, a readable path that matches it.
function Get-AppProcesses {
    param($Spec)
    @(Get-Process -Name $Spec.Process -ErrorAction SilentlyContinue | Where-Object {
            if (-not $Spec.Pattern) { return $true }
            $path = $null
            try { $path = $_.Path } catch { $path = $null }
            $path -and ($path -match $Spec.Pattern)
        })
}

# Restarts one editor. Returns restarted, still-open, not-running, error or dryrun.
function Restart-Editor {
    param([string]$Id, $Spec)
    $running = @(Get-AppProcesses $Spec)
    if ($running.Count -eq 0) {
        Write-Host "$Id is not running."
        return 'not-running'
    }
    # The main process (the one with the window) tells the executable to start again.
    $main = @($running | Where-Object { $_.MainWindowHandle -ne 0 })
    $exe = $null
    foreach ($p in @($main + $running)) {
        try { if ($p.Path) { $exe = $p.Path; break } } catch { Write-Verbose "No path for pid $($p.Id)." }
    }
    $target = if ($StartCommand) { $StartCommand } else { $exe }

    if ($DryRun) {
        foreach ($p in $main) { Write-Host "DRYRUN close $Id pid $($p.Id)" }
        Write-Host "DRYRUN wait up to $TimeoutSeconds s, never force-close; then start $target"
        return 'dryrun'
    }

    foreach ($p in $main) {
        # A normal close: the app may ask the user to save. Never Stop-Process.
        [void]$p.CloseMainWindow()
    }
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline -and @(Get-AppProcesses $Spec).Count -gt 0) { Start-Sleep -Milliseconds 300 }
    if (@(Get-AppProcesses $Spec).Count -gt 0) {
        Write-Host "$Id is still open: it was asked to close and is left alone."
        return 'still-open'
    }
    if (-not $target) {
        Write-Host "$Id was closed but its executable path is unknown: not started again."
        return 'error'
    }
    Start-Process -FilePath $target
    Write-Host "Started $Id $target"
    return 'restarted'
}

$results = @{}
try {
    $ids = @($Apps -split '[,; ]+' | Where-Object { $_ } | ForEach-Object { $_.ToLowerInvariant() } | Select-Object -Unique)
    foreach ($id in $ids) {
        $result = 'error'
        try {
            if ($id -eq 'claude') {
                $splat = @{}
                if ($DryRun) { $splat['DryRun'] = $true }
                & $ClaudeScript @splat
                $code = $LASTEXITCODE
                if ($code -eq 0) { $result = if ($DryRun) { 'dryrun' } else { 'restarted' } }
                elseif ($code -eq 5) { $result = 'still-open' }
            }
            elseif ($known.ContainsKey($id)) {
                $spec = @{ Process = $known[$id].Process; Pattern = $known[$id].Pattern }
                if ($ProcessName) { $spec.Process = $ProcessName; $spec.Pattern = $PathPattern }
                $result = Restart-Editor -Id $id -Spec $spec
            }
            else { Write-Host "Unknown app id: $id" }
        }
        catch { Write-Host "Restart of $id failed: $($_.Exception.Message)" }
        $results[$id] = $result
        Write-Host "RESULT $id $result"
    }
}
catch {
    Write-Host "Restart failed: $($_.Exception.Message)"
    exit 1
}

if (@($results.Values | Where-Object { $_ -eq 'still-open' }).Count -gt 0) { exit 5 }
if ($results.Count -eq 0 -or @($results.Values | Where-Object { $_ -eq 'error' }).Count -gt 0) { exit 1 }
exit 0
