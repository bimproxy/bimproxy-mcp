# Copyright 2026 The BIMproxy Authors
# SPDX-License-Identifier: Apache-2.0

<#
.SYNOPSIS
  Restarts Claude Desktop (the "Restart Claude" button of the setup). ASCII only, Windows PowerShell 5.1 compatible.
.DESCRIPTION
  The click on "Restart Claude" is the user's explicit consent to close Claude Desktop, so this script may force-close
  it, but only as the last step and only Claude Desktop:
  1. Finds the Claude Desktop processes: image name Claude whose executable is under WindowsApps (packaged app) or
     AnthropicClaude (classic install). A claude.exe of Claude Code started from a terminal lives elsewhere and is
     never touched. A process whose path cannot be read is never touched.
  2. Asks them to close the polite way: taskkill WITHOUT /F (it posts WM_CLOSE to the top-level windows). Waits up to
     -PoliteSeconds (3 s: Claude Desktop rarely exits this way; it often keeps running in the tray, its helper
     processes stay).
  3. Force-closes (Stop-Process -Force) the Claude Desktop processes that REMAIN (same path filter as step 1), then
     waits up to -TimeoutSeconds until they are gone.
  4. Starts Claude Desktop again: the packaged app through its AppUserModelID (found with Get-StartApps, the
     Claude_<publisher>!App package family: never hard-coded) with explorer.exe shell:AppsFolder\<AUMID>, or the
     classic install through its executable.
  Exit codes: 0 restarted (or started when it was not running), 5 still open after the force step (or only processes
  with an unreadable path exist: they are left alone), 6 Claude Desktop not found (nothing to start), 1 other error.
  With exit code 5 the user quits Claude from its tray icon and opens it again.
  The parameters other than -DryRun exist for the tests (a fake process name and path, a fake start command); the
  setup passes none of them.
.PARAMETER DryRun
  Prints what would be closed politely, force-closed if still running, and started; changes nothing.
#>
[CmdletBinding()]
param(
    [string]$ProcessName = 'Claude',
    [string]$PathPattern = 'WindowsApps|AnthropicClaude',
    [int]$TimeoutSeconds = 10,
    [int]$PoliteSeconds = 3,
    [string]$LocalAppData = $env:LOCALAPPDATA,
    [string]$StartCommand,
    [switch]$DryRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# The Claude Desktop processes: matching name, readable path that matches the pattern.
function Get-ClaudeDesktopProcesses {
    @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue | Where-Object {
            $path = $null
            try { $path = $_.Path } catch { $path = $null }
            $path -and ($path -match $PathPattern)
        })
}

# Claude processes whose path cannot be read: they may be Claude Desktop (never treated as "not running").
function Get-UnreadableClaudeProcesses {
    @(Get-Process -Name $ProcessName -ErrorAction SilentlyContinue | Where-Object {
            $path = $null
            try { $path = $_.Path } catch { $path = $null }
            -not $path
        })
}

# The way to start Claude Desktop again: a hashtable with Kind (packaged, exe, command) and Target, or $null.
function Find-ClaudeStart {
    param([string]$KnownExe)
    if ($StartCommand) { return @{ Kind = 'command'; Target = $StartCommand } }
    $app = $null
    try {
        $app = @(Get-StartApps -ErrorAction Stop | Where-Object { $_.AppID -match '^Claude_[0-9a-z]+!' } | Select-Object -First 1)
    }
    catch { Write-Verbose "Get-StartApps unavailable: $($_.Exception.Message)" }
    if ($app.Count -gt 0) { return @{ Kind = 'packaged'; Target = $app[0].AppID } }
    $candidates = @()
    if ($KnownExe -and ($KnownExe -match 'AnthropicClaude')) { $candidates += $KnownExe }
    $classic = Join-Path $LocalAppData 'AnthropicClaude'
    if (Test-Path $classic) {
        $candidates += Join-Path $classic 'claude.exe'
        $candidates += @(Get-ChildItem $classic -Directory -Filter 'app-*' | Sort-Object Name -Descending | ForEach-Object { Join-Path $_.FullName 'claude.exe' })
    }
    foreach ($c in $candidates) { if (Test-Path $c) { return @{ Kind = 'exe'; Target = $c } } }
    return $null
}

try {
    $running = @(Get-ClaudeDesktopProcesses)
    $knownExe = if ($running.Count -gt 0) { $running[0].Path } else { '' }
    $unreadable = @(Get-UnreadableClaudeProcesses)
    # Claude processes exist but none has a readable path: do not assume Claude is closed, start nothing.
    $undecidable = ($running.Count -eq 0 -and $unreadable.Count -gt 0)

    if ($DryRun) {
        foreach ($p in $running) { Write-Host "DRYRUN close pid $($p.Id) $($p.Path)" }
        if ($running.Count -gt 0) { Write-Host "DRYRUN then force-close the Claude Desktop processes still running after $([Math]::Min($PoliteSeconds, $TimeoutSeconds)) s ($($running.Count) now)" }
        if ($undecidable) { Write-Host 'DRYRUN Claude processes with an unreadable path: would exit 5, start nothing'; exit 0 }
        if ($running.Count -eq 0) { Write-Host 'DRYRUN Claude Desktop is not running' }
        $plan = Find-ClaudeStart -KnownExe $knownExe
        if ($plan) { Write-Host "DRYRUN start $($plan.Kind) $($plan.Target)" } else { Write-Host 'DRYRUN nothing to start' }
        exit 0
    }

    if ($undecidable) {
        Write-Host 'Claude is still open. Quit Claude from its tray icon (right-click, Quit), then open it again.'
        exit 5
    }

    if ($running.Count -gt 0) {
        foreach ($p in $running) {
            # No /F here: the windows are asked to close first.
            # A process without a window makes taskkill print an error: that is expected, never fatal (hence Continue).
            & { $ErrorActionPreference = 'Continue'; & "$env:SystemRoot\System32\taskkill.exe" /PID $p.Id *> $null }
        }
        $deadline = (Get-Date).AddSeconds([Math]::Min($PoliteSeconds, $TimeoutSeconds))
        while ((Get-Date) -lt $deadline -and @(Get-ClaudeDesktopProcesses).Count -gt 0) { Start-Sleep -Milliseconds 300 }
        # Claude Desktop stays in the tray: the user clicked "Restart Claude", so the Claude Desktop processes that
        # remain (same path filter) are force-closed. Nothing else is touched.
        foreach ($p in @(Get-ClaudeDesktopProcesses)) {
            Write-Host "Force-closing pid $($p.Id)"
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
        }
        $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
        while ((Get-Date) -lt $deadline -and @(Get-ClaudeDesktopProcesses).Count -gt 0) { Start-Sleep -Milliseconds 300 }
        if (@(Get-ClaudeDesktopProcesses).Count -gt 0) {
            Write-Host 'Claude is still open. Quit Claude from its tray icon (right-click, Quit), then open it again.'
            exit 5
        }
        # Let the packaged app release its single-instance lock before it is started again.
        Start-Sleep -Seconds 1
    }

    $start = Find-ClaudeStart -KnownExe $knownExe
    if ($null -eq $start) {
        Write-Host 'Claude Desktop was not found: nothing to start.'
        exit 6
    }
    if ($start.Kind -eq 'packaged') { Start-Process -FilePath 'explorer.exe' -ArgumentList ('shell:AppsFolder\' + $start.Target) }
    else { Start-Process -FilePath $start.Target }
    Write-Host "Started $($start.Kind) $($start.Target)"
    exit 0
}
catch {
    Write-Host "Restart failed: $($_.Exception.Message)"
    exit 1
}
